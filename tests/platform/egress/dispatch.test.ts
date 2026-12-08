// F08 外发判定与派发闸门：真实环回接收端统计请求与摘要，拒绝路径必须零字节发送。
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import test from "node:test";
import type { EgressPolicy, Sha256 } from "../../../packages/contracts/src/index.ts";
import {
    EgressDispatch,
    EgressPolicyEngine,
    nodeHttpTransport,
    type EgressDecision,
    type EgressDestination,
    type EgressRequest,
} from "../../../packages/workspace-service/src/policies/egress.ts";

const policyId = "5d1f4a7e-6c1b-4f4a-9d1e-2b3c4d5e6f70";
const projectId = "8b2c9f10-3d4e-4a5b-8c6d-7e8f9012a3b4";
const proposedDecisionId = "0d5e8a3c-1111-4aaa-8bbb-1234567890ab";
const chatDestination: EgressDestination = { providerId: "provider-chat", endpointIdentity: "loopback:chat" };

function sha256(bytes: Buffer): Sha256 {
    return createHash("sha256").update(bytes).digest("hex");
}

function makePolicy(overrides: Partial<EgressPolicy> = {}): EgressPolicy {
    return {
        id: policyId,
        revision: 1,
        projectId,
        mode: "allowed-destinations",
        destinations: [{ providerId: "provider-chat", endpointIdentity: "loopback:chat", purposes: ["chat", "embedding"] }],
        allowedSourceScopes: ["project:demo"],
        permissionEpoch: 1,
        ...overrides,
    };
}

function chatRequest(bytes: Buffer, overrides: Partial<EgressRequest> = {}): EgressRequest {
    return {
        purpose: "chat",
        destination: chatDestination,
        manifestDigest: sha256(bytes),
        sourceScopes: ["project:demo"],
        ...overrides,
    };
}

interface ReceivedRequest {
    method: string;
    path: string;
    digest: Sha256;
    bytes: Buffer;
}

interface Receiver {
    port: number;
    requests: ReceivedRequest[];
    close(): Promise<void>;
}

async function startReceiver(): Promise<Receiver> {
    const requests: ReceivedRequest[] = [];
    const server = createServer((request, response) => {
        const chunks: Buffer[] = [];
        request.on("data", (chunk: Buffer) => chunks.push(chunk));
        request.on("end", () => {
            const bytes = Buffer.concat(chunks);
            requests.push({ method: request.method ?? "", path: request.url ?? "", digest: sha256(bytes), bytes });
            response.writeHead(200, { "content-type": "application/json" });
            response.end(JSON.stringify({ received: requests.length }));
        });
    });
    await new Promise<void>((resolve, reject) => {
        server.once("error", reject);
        server.listen(0, "127.0.0.1", () => { server.off("error", reject); resolve(); });
    });
    return {
        port: (server.address() as AddressInfo).port,
        requests,
        close: () => new Promise<void>((resolve, reject) => server.close(error => error ? reject(error) : resolve())),
    };
}

function dispatchTo(engine: EgressPolicyEngine, port: number, path = "/send"): EgressDispatch {
    return new EgressDispatch(engine, nodeHttpTransport(() => new URL(`http://127.0.0.1:${port}${path}`)));
}

test("AP09.06 allowed-destinations chat dispatches the frozen manifest to a listed loopback receiver", async () => {
    const receiver = await startReceiver();
    try {
        const body = Buffer.from(JSON.stringify({ messages: [{ role: "user", text: "核对供电时序" }] }), "utf8");
        const engine = new EgressPolicyEngine(makePolicy(), new Set<string>(), [chatDestination]);
        const decision: EgressDecision = engine.evaluate(chatRequest(body, { decisionId: proposedDecisionId }));
        assert.equal(decision.decision, "allowed");
        assert.equal(decision.decisionId, proposedDecisionId);
        assert.equal(decision.policyRevision, 1);
        assert.equal(decision.permissionEpoch, 1);
        assert.equal(decision.manifestDigest, sha256(body));
        assert.deepEqual(decision.destination, chatDestination);
        assert.deepEqual(decision.sourceScopes, ["project:demo"]);
        assert.equal(decision.decidedAtSequence, 1);
        assert.equal(Object.isFrozen(decision), true);
        assert.equal(Object.isFrozen(decision.destination), true);
        assert.equal(Object.isFrozen(decision.sourceScopes), true);

        const dispatch = dispatchTo(engine, receiver.port, "/v1/chat");
        const receipt = await dispatch.send(decision, { bytes: body, digest: sha256(body) });
        assert.equal(receipt.status, 200);
        assert.equal(receipt.responseDigest, sha256(Buffer.from(JSON.stringify({ received: 1 }), "utf8")));
        assert.equal(receiver.requests.length, 1);
        assert.equal(receiver.requests[0].method, "POST");
        assert.equal(receiver.requests[0].path, "/v1/chat");
        assert.equal(receiver.requests[0].digest, sha256(body));
        assert.deepEqual(receiver.requests[0].bytes, body);
    } finally {
        await receiver.close();
    }
});

test("AP09.06 local-only admits only verified local inference endpoints, never name-matched providers", async () => {
    const receiver = await startReceiver();
    try {
        const body = Buffer.from("local inference prompt", "utf8");
        const verified = { providerId: "ollama-local", endpointIdentity: "loopback:verified-local" };
        const named = { providerId: "ollama-local", endpointIdentity: "loopback:unverified-local" };
        const engine = new EgressPolicyEngine(
            makePolicy({ mode: "local-only", destinations: [] }), new Set(["loopback:verified-local"]));
        assert.throws(() => engine.evaluate(chatRequest(body, { destination: named })), { code: "EgressDenied" });
        const decision = engine.evaluate(chatRequest(body, { destination: verified }));
        assert.equal(decision.decision, "allowed");
        assert.equal((await dispatchTo(engine, receiver.port, "/local").send(decision, { bytes: body, digest: sha256(body) })).status, 200);
        assert.equal(receiver.requests.length, 1);
        assert.equal(receiver.requests[0].digest, sha256(body));
        // local-only 策略不得登记目的地，构造即按契约拒绝。
        assert.throws(() => new EgressPolicyEngine(makePolicy({ mode: "local-only" }), new Set<string>()), { code: "InvalidContract" });
    } finally {
        await receiver.close();
    }
});

test("AP09.06 purpose grants, exact destination entries and source scopes gate decisions", () => {
    const body = Buffer.from("embedding probe", "utf8");
    const engine = new EgressPolicyEngine(makePolicy({
        destinations: [{ providerId: "provider-embed", endpointIdentity: "loopback:embed", purposes: ["embedding"] }],
    }), new Set<string>());
    const request: EgressRequest = {
        purpose: "chat",
        destination: { providerId: "provider-embed", endpointIdentity: "loopback:embed" },
        manifestDigest: sha256(body),
        sourceScopes: ["project:demo"],
    };
    assert.throws(() => engine.evaluate(request), { code: "EgressDenied" });
    assert.throws(() => engine.evaluate({ ...request, purpose: "embedding", sourceScopes: ["project:demo", "knowledge:secret"] }), { code: "PermissionDenied" });
    // 目的地条目要求 providerId 与 endpointIdentity 同时精确匹配。
    assert.throws(() => engine.evaluate({
        ...request, purpose: "embedding", destination: { providerId: "provider-other", endpointIdentity: "loopback:embed" },
    }), { code: "EgressDenied" });
    const allowed = engine.evaluate({ ...request, purpose: "embedding" });
    assert.equal(allowed.decision, "allowed");
    assert.equal(allowed.purpose, "embedding");
});

test("AP09.06 a decision queued before revocation refuses dispatch with zero requests", async () => {
    const receiver = await startReceiver();
    try {
        const body = Buffer.from("queued prompt", "utf8");
        const engine = new EgressPolicyEngine(makePolicy(), new Set<string>(), [chatDestination]);
        const decision = engine.evaluate(chatRequest(body));
        assert.equal(receiver.requests.length, 0);
        // 撤权推进 epoch：排队决策在 dispatch 前被拒，接收端零请求。
        engine.invalidate(makePolicy({ revision: 2, permissionEpoch: 2 }));
        const dispatch = dispatchTo(engine, receiver.port);
        await assert.rejects(dispatch.send(decision, { bytes: body, digest: sha256(body) }), { code: "EgressDenied" });
        assert.equal(receiver.requests.length, 0);
        // 撤权不是永久封锁：按新版本重新判定后可正常发送。
        const renewed = engine.evaluate(chatRequest(body));
        assert.equal(renewed.policyRevision, 2);
        assert.equal(renewed.permissionEpoch, 2);
        assert.equal((await dispatch.send(renewed, { bytes: body, digest: sha256(body) })).status, 200);
        assert.equal(receiver.requests.length, 1);
    } finally {
        await receiver.close();
    }
});

test("AP09.06 destination and route candidate changes after queueing deny the old endpoint", async () => {
    const first = await startReceiver();
    const second = await startReceiver();
    try {
        const body = Buffer.from("route me", "utf8");
        const endpointA = { providerId: "provider-a", endpointIdentity: "loopback:a" };
        const endpointB = { providerId: "provider-b", endpointIdentity: "loopback:b" };
        const policy = makePolicy({
            destinations: [
                { ...endpointA, purposes: ["chat"] },
                { ...endpointB, purposes: ["chat"] },
            ],
        });
        const engine = new EgressPolicyEngine(policy, new Set<string>(), [endpointA, endpointB]);
        const decisionA = engine.evaluate(chatRequest(body, { destination: endpointA }));
        const ports: Record<string, number> = { "loopback:a": first.port, "loopback:b": second.port };
        const dispatch = new EgressDispatch(engine, nodeHttpTransport(destination =>
            new URL(`http://127.0.0.1:${ports[destination.endpointIdentity]}/send`)));

        // 路由池收缩：版本未变也必须在 dispatch 前拒绝旧决策。
        engine.invalidate(policy, { routeCandidates: [endpointB] });
        await assert.rejects(dispatch.send(decisionA, { bytes: body, digest: sha256(body) }), { code: "EgressDenied" });
        assert.equal(first.requests.length, 0);
        assert.throws(() => engine.evaluate(chatRequest(body, { destination: endpointA })), { code: "EgressDenied" });

        // 策略移除目的地 A 后，旧决策与新判定都拒绝，A 端始终零请求。
        engine.invalidate(makePolicy({
            revision: 2,
            permissionEpoch: 2,
            destinations: [{ ...endpointB, purposes: ["chat"] }],
        }), { routeCandidates: [endpointB] });
        await assert.rejects(dispatch.send(decisionA, { bytes: body, digest: sha256(body) }), { code: "EgressDenied" });
        assert.equal(first.requests.length, 0);
        assert.throws(() => engine.evaluate(chatRequest(body, { destination: endpointA })), { code: "EgressDenied" });

        // 仍在范围内的 B 按新版本可发送，且只打到 B。
        const decisionB = engine.evaluate(chatRequest(body, { destination: endpointB }));
        assert.equal((await dispatch.send(decisionB, { bytes: body, digest: sha256(body) })).status, 200);
        assert.equal(second.requests.length, 1);
        assert.equal(first.requests.length, 0);
    } finally {
        await first.close();
        await second.close();
    }
});

test("AP09.06 zero-byte and hash-substituted payloads are refused before the transport runs", async () => {
    const receiver = await startReceiver();
    try {
        const body = Buffer.from("attachment bytes", "utf8");
        const engine = new EgressPolicyEngine(makePolicy(), new Set<string>(), [chatDestination]);
        const decision = engine.evaluate(chatRequest(body));
        const dispatch = dispatchTo(engine, receiver.port);

        await assert.rejects(dispatch.send(decision, { bytes: Buffer.alloc(0), digest: sha256(Buffer.alloc(0)) }), { code: "AttachmentInvalid" });
        await assert.rejects(dispatch.send(decision, { bytes: body, digest: sha256(Buffer.from("substituted", "utf8")) }), { code: "AttachmentInvalid" });
        // dispatch 之外的复核同样拒绝替换过的清单与目的地。
        assert.throws(() => engine.requireCurrent(decision, { manifestDigest: sha256(Buffer.from("other", "utf8")) }), { code: "EgressDenied" });
        assert.throws(() => engine.requireCurrent(decision, {
            destination: { providerId: "provider-chat", endpointIdentity: "loopback:other" },
        }), { code: "EgressDenied" });
        assert.equal(receiver.requests.length, 0);

        // 未被替换的报文可发送，接收端看到原始摘要。
        assert.equal((await dispatch.send(decision, { bytes: body, digest: sha256(body) })).status, 200);
        assert.equal(receiver.requests.length, 1);
        assert.equal(receiver.requests[0].digest, sha256(body));
    } finally {
        await receiver.close();
    }
});

test("AP15.06 revoked source scopes refuse queued dispatch with PermissionDenied and zero requests", async () => {
    const receiver = await startReceiver();
    try {
        const body = Buffer.from("knowledge prompt", "utf8");
        const engine = new EgressPolicyEngine(
            makePolicy({ allowedSourceScopes: ["project:demo", "knowledge:battery"] }), new Set<string>(), [chatDestination]);
        const decision = engine.evaluate(chatRequest(body, { sourceScopes: ["project:demo", "knowledge:battery"] }));
        assert.deepEqual(decision.sourceScopes, ["knowledge:battery", "project:demo"]);
        // 调用方夹带决策之外的来源范围 => PermissionDenied。
        assert.throws(() => engine.requireCurrent(decision, {
            sourceScopes: ["project:demo", "knowledge:battery", "knowledge:secret"],
        }), { code: "PermissionDenied" });

        // 来源撤权（即使同时推进版本）先报 PermissionDenied；接收端零请求。
        engine.invalidate(makePolicy({
            revision: 2,
            permissionEpoch: 2,
            allowedSourceScopes: ["project:demo"],
        }), { routeCandidates: [chatDestination] });
        const dispatch = dispatchTo(engine, receiver.port);
        await assert.rejects(dispatch.send(decision, { bytes: body, digest: sha256(body) }), { code: "PermissionDenied" });
        assert.equal(receiver.requests.length, 0);
        // 判定输入携带已撤权范围时直接拒绝，不产生决策。
        assert.throws(() => engine.evaluate(chatRequest(body, { sourceScopes: ["project:demo", "knowledge:battery"] })), { code: "PermissionDenied" });
        assert.equal(receiver.requests.length, 0);
    } finally {
        await receiver.close();
    }
});

test("AP09.06 policy shape is validated and stale policy replacements are refused", () => {
    const body = Buffer.from("policy checks", "utf8");
    const engine = new EgressPolicyEngine(makePolicy({ revision: 3, permissionEpoch: 4 }), new Set<string>(), [chatDestination]);
    const decision = engine.evaluate(chatRequest(body));
    assert.throws(() => engine.invalidate(makePolicy({ revision: 2, permissionEpoch: 4 })), { code: "PreviewStale" });
    assert.throws(() => engine.invalidate(makePolicy({ revision: 3, permissionEpoch: 3 })), { code: "PreviewStale" });
    // 被拒绝的替换不改变当前策略，原决策仍然有效。
    assert.equal(engine.requireCurrent(decision), decision);
    assert.throws(() => new EgressPolicyEngine(makePolicy({ revision: -1 }), new Set<string>()), { code: "InvalidContract" });
    const bogus = {
        id: policyId, revision: 0, projectId, mode: "allowed-destinations",
        destinations: [{ providerId: "p", endpointIdentity: "e", purposes: ["bogus"] }],
        allowedSourceScopes: [], permissionEpoch: 0,
    } as unknown as EgressPolicy;
    assert.throws(() => new EgressPolicyEngine(bogus, new Set<string>()), { code: "InvalidContract" });
    // 同版本替换仅用于刷新路由/验证集合，之后判定继续可用。
    engine.invalidate(makePolicy({ revision: 3, permissionEpoch: 4 }), { verifiedLocalEndpoints: [] });
    assert.equal(engine.requireCurrent(decision), decision);
});
