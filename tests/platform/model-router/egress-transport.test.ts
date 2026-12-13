// F09 real transport: the OpenAI-compatible Responses factory posts the exact
// egress payload bytes with the bound credential, returns status + response
// digest, and never calls fetch on provider mismatch or network failure
// (failures surface upstream as EgressDenied). Fetch is stubbed here; the
// live endpoint is exercised only by operator-run verification, not CI.
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import test from "node:test";
import type { EgressPolicy, Sha256 } from "../../../packages/contracts/src/index.ts";
import { MemoryCredentialStore } from "../../../packages/model-router/src/credentials.ts";
import { ModelEgressAdapter, type ModelEgressRequest } from "../../../packages/model-router/src/egress-adapter.ts";
import { createOpenAiResponsesTransport } from "../../../packages/model-router/src/openai-responses-transport.ts";
import type { FetchLike } from "../../../packages/model-router/src/provider.ts";
import {
    EgressPolicyEngine,
    type EgressDestination,
    type EgressTransportPayload,
} from "../../../packages/workspace-service/src/policies/egress.ts";

const credentialId = "7b1f4a7e-6c1b-4f4a-9d1e-2b3c4d5e6f70";
const policyId = "5d1f4a7e-6c1b-4f4a-9d1e-2b3c4d5e6f70";
const projectId = "8b2c9f10-3d4e-4a5b-8c6d-7e8f9012a3b4";
const destination: EgressDestination = { providerId: "provider-chat", endpointIdentity: "unit:responses" };
const body = Buffer.from(JSON.stringify({ model: "gpt-6.1-sol", input: "ping" }), "utf8");
const stubResponseBody = "{\"status\":\"completed\"}";

function sha256(bytes: Buffer): Sha256 {
    return createHash("sha256").update(bytes).digest("hex");
}

function policy(): EgressPolicy {
    return {
        id: policyId,
        revision: 1,
        projectId,
        mode: "allowed-destinations",
        destinations: [{ providerId: "provider-chat", endpointIdentity: "unit:responses", purposes: ["chat"] }],
        allowedSourceScopes: ["project:demo"],
        permissionEpoch: 1,
    };
}

interface CapturedCall {
    url: string;
    authorization: string | undefined;
    bodyText: string;
}

function harness(fetchImpl: FetchLike) {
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
    const adapter = new ModelEgressAdapter(
        credentials,
        engine,
        createOpenAiResponsesTransport({
            baseUrl: "https://unit.test/v1/",
            providerId: "provider-chat",
            endpointIdentity: "unit:responses",
            fetchImpl,
        }),
    );
    const request: ModelEgressRequest = {
        credential: created.ref,
        purpose: "chat",
        destination,
        manifestDigest: sha256(body),
        sourceScopes: ["project:demo"],
    };
    const payload: EgressTransportPayload = { bytes: body, digest: sha256(body) };
    return { adapter, created, engine, request, payload };
}

test("responses transport posts exact payload bytes with bound credential and digests the response", async () => {
    const calls: CapturedCall[] = [];
    const fetchImpl: FetchLike = async (input, init) => {
        calls.push({
            url: String(input),
            authorization: new Headers(init?.headers).get("authorization") ?? undefined,
            bodyText: Buffer.from(init?.body as Uint8Array).toString("utf8"),
        });
        return new Response(stubResponseBody, { status: 200, headers: { "content-type": "application/json" } });
    };
    const { adapter, request, payload } = harness(fetchImpl);
    const outcome = await adapter.send(request, payload);
    assert.equal(calls.length, 1);
    assert.equal(calls[0]!.url, "https://unit.test/v1/responses");
    assert.equal(calls[0]!.authorization, "Bearer sk-test-secret");
    assert.equal(calls[0]!.bodyText, body.toString("utf8"));
    assert.equal(outcome.status, 200);
    assert.equal(outcome.responseDigest, sha256(Buffer.from(stubResponseBody, "utf8")));
    assert.equal(outcome.credentialId, credentialId);
});

test("responses transport refuses a mismatched provider destination before any fetch", async () => {
    let fetchCalls = 0;
    const fetchImpl: FetchLike = async () => {
        fetchCalls += 1;
        return new Response("{}", { status: 200 });
    };
    const { adapter, request, payload } = harness(fetchImpl);
    await assert.rejects(
        () => adapter.send({ ...request, destination: { providerId: "provider-other", endpointIdentity: "unit:responses" } }, payload),
        { code: "EgressDenied" },
    );
    assert.equal(fetchCalls, 0);
});

test("responses transport refuses a different endpoint identity for the same provider before any fetch", async () => {
    let fetchCalls = 0;
    const fetchImpl: FetchLike = async () => {
        fetchCalls += 1;
        return new Response("{}", { status: 200 });
    };
    const { created, engine } = harness(fetchImpl);
    const decision = engine.evaluate({
        purpose: "chat",
        destination,
        manifestDigest: sha256(body),
        sourceScopes: ["project:demo"],
    });
    const transport = createOpenAiResponsesTransport({
        baseUrl: "https://unit.test/v1",
        providerId: "provider-chat",
        endpointIdentity: "unit:responses",
        fetchImpl,
    })({ ref: created.ref, secretVersion: created.secretVersion, secret: Buffer.from("sk-test-secret", "utf8") }, destination, decision);
    await assert.rejects(
        () => transport.send(
            { providerId: "provider-chat", endpointIdentity: "unit:other" },
            { bytes: body, digest: sha256(body) },
        ),
    );
    assert.equal(fetchCalls, 0);
});

test("responses transport network failure surfaces as EgressDenied", async () => {
    const fetchImpl: FetchLike = async () => {
        throw new Error("ECONNREFUSED unit.test");
    };
    const { adapter, request, payload } = harness(fetchImpl);
    await assert.rejects(() => adapter.send(request, payload), { code: "EgressDenied" });
});
