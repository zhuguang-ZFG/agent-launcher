// F11：CLI 会话附着只经 Host 同一用户管道；owner 字段映射、nonce 绑定和拒绝路径都有明确回执。

import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { createServer, type Socket } from "node:net";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { randomUUID } from "node:crypto";
import { attachHostSession, findHostOwner, ownerBinding } from "../../../apps/cli/src/host-session.mjs";

function descriptor() {
    return {
        ownerId: randomUUID(),
        dataRoot: { schemaVersion: 1, rootId: randomUUID(), canonicalPath: "C:/root", volumeIdentity: "v", realPathIdentity: "p" },
        userSid: "S-1-5-21-1",
        logonSessionId: "123456",
        bootIdentity: "boot",
        processIdentity: { pid: 1, startedAt: "2026-01-01T00:00:00Z", executableDigest: "a".repeat(64) },
        ownerEpoch: randomUUID(),
        restoreGeneration: randomUUID(),
        hostAuthorityId: randomUUID(),
        authorityEpoch: randomUUID(),
        hostClaimId: randomUUID(),
        protocolVersion: 1,
        productVersion: "0.1.0-test",
        endpoint: "ChipDeck-Coordinator-test",
        state: "starting",
    };
}

type Owner = ReturnType<typeof descriptor>;
type WireRequest = Record<string, any>;

function scenario(t: TestContext, owner: Owner = descriptor()) {
    const root = mkdtempSync(join(tmpdir(), "chipdeck-host-session-"));
    const cwd = join(root, "nested", "deeper");
    mkdirSync(cwd, { recursive: true });
    writeFileSync(join(root, ".chipdeck-owner.json"), JSON.stringify(owner));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    return { root, cwd, owner };
}

function pipe(owner: Owner) {
    return `\\\\.\\pipe\\ChipDeck-Session-${owner.hostClaimId}`;
}

function listen(t: TestContext, endpoint: string, handler: (request: WireRequest, socket: Socket) => void): Promise<WireRequest[]> {
    const requests: WireRequest[] = [];
    const server = createServer((socket) => {
        let buffer = Buffer.alloc(0);
        let expected = -1;
        socket.on("data", (chunk) => {
            buffer = buffer.length === 0 ? chunk : Buffer.concat([buffer, chunk]);
            if (expected < 0) {
                if (buffer.length < 4) return;
                expected = buffer.readUInt32LE(0);
                buffer = buffer.subarray(4);
            }
            if (buffer.length < expected) return;
            const request = JSON.parse(buffer.subarray(0, expected).toString("utf8"));
            requests.push(request);
            handler(request, socket);
        });
    });
    return new Promise((resolve, reject) => {
        server.once("error", reject);
        server.listen(endpoint, () => {
            t.after(() => server.close());
            resolve(requests);
        });
    });
}

function reply(socket: Socket, value: unknown) {
    const body = Buffer.from(JSON.stringify(value));
    const header = Buffer.allocUnsafe(4);
    header.writeUInt32LE(body.length, 0);
    socket.end(Buffer.concat([header, body]));
}

test("F11 CLI maps the owner descriptor and attaches through the Host pipe", async (t) => {
    const { cwd, owner } = scenario(t);
    const sessionId = randomUUID();
    const projectId = randomUUID();
    const targetId = randomUUID();
    const found = findHostOwner(cwd);
    assert.equal(found.descriptor.hostClaimId, owner.hostClaimId);
    assert.deepEqual(ownerBinding(owner), {
        rootId: owner.dataRoot.rootId,
        restoreGeneration: owner.restoreGeneration,
        ownerId: owner.ownerId,
        ownerEpoch: owner.ownerEpoch,
        userSid: owner.userSid,
        hostAuthorityId: owner.hostAuthorityId,
        authorityEpoch: owner.authorityEpoch,
        rootClaimId: owner.hostClaimId,
        ownerLogonSessionId: owner.logonSessionId,
    });
    const requests = await listen(t, pipe(owner), (request, socket) => {
        assert.equal(request.protocolVersion, 1);
        assert.equal(request.name, "session.attach");
        assert.equal(request.authorityId, owner.hostAuthorityId);
        assert.equal(request.authorityEpoch, owner.authorityEpoch);
        assert.equal(request.owner.rootId, owner.dataRoot.rootId);
        assert.equal(request.owner.rootClaimId, owner.hostClaimId);
        assert.equal(request.owner.ownerLogonSessionId, owner.logonSessionId);
        assert.equal(request.request.sessionId, sessionId);
        assert.equal(request.request.create, true);
        assert.equal(request.request.projectId, projectId);
        assert.equal(request.request.targetId, targetId);
        reply(socket, { protocolVersion: 1, nonce: request.nonce, error: null,
            result: { sessionId, created: true, snapshot: { sessionId, phase: "idle" } } });
    });
    const result = await attachHostSession({ cwd, sessionId, create: true, projectId, targetId });
    assert.equal(result.sessionId, sessionId);
    assert.equal(result.created, true);
    assert.equal(result.snapshot.phase, "idle");
    assert.equal(requests.length, 1);
    assert.equal(requests[0].nonce.length, 64);
});

test("F11 CLI refuses a missing owner descriptor and an unbound root", (t) => {
    const directory = mkdtempSync(join(tmpdir(), "chipdeck-host-session-"));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    assert.throws(() => findHostOwner(directory), { code: "HostAuthorityUnavailable" });
    assert.throws(() => ownerBinding({ protocolVersion: 1 }), { code: "HostAuthorityUnavailable" });
});

test("F11 CLI preserves Host refusal codes and rejects a foreign nonce", async (t) => {
    const { cwd, owner } = scenario(t);
    const requests = await listen(t, pipe(owner), (request, socket) => {
        if (requests.length === 1) {
            reply(socket, { protocolVersion: 1, nonce: request.nonce, result: null, error: "InvalidInput" });
            return;
        }
        reply(socket, { protocolVersion: 1, nonce: "0".repeat(64), result: null, error: null });
    });
    await assert.rejects(attachHostSession({ cwd, sessionId: randomUUID() }), { code: "InvalidInput" });
    await assert.rejects(attachHostSession({ cwd, sessionId: randomUUID() }), { code: "OwnerIdentityMismatch" });
    assert.equal(requests.length, 2);
});

test("F11 CLI rejects an oversized reply frame", async (t) => {
    const { cwd, owner } = scenario(t);
    await listen(t, pipe(owner), (_request, socket) => {
        const header = Buffer.allocUnsafe(4);
        header.writeUInt32LE(65_537, 0);
        socket.end(header);
    });
    await assert.rejects(attachHostSession({ cwd, sessionId: randomUUID() }), { code: "InvalidContract" });
});
