// F06 8b: inherited bootstrap control and authenticated root pipe; isolated Node fixture only.
import assert from "node:assert/strict";
import { spawn, type ChildProcessWithoutNullStreams } from "node:child_process";
import { createHmac, randomBytes, randomUUID } from "node:crypto";
import { once } from "node:events";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { createServer, type Socket } from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test, { type TestContext } from "node:test";
import type { RootOwnerBinding } from "../../../packages/contracts/src/index.ts";
import { bindRootControl, checkedRootDrainIntent, type RootDrainIntent } from "../../../packages/workspace-service/src/lifecycle/root-drain.ts";

const bootstrap = fileURLToPath(new URL("../../../packages/workspace-service/src/bootstrap.ts", import.meta.url));
const binding: RootOwnerBinding = {
    rootId: randomUUID(), restoreGeneration: randomUUID(), ownerId: randomUUID(), ownerEpoch: randomUUID(),
    userSid: "S-1-5-21-9-9-9-1001", hostAuthorityId: randomUUID(), authorityEpoch: randomUUID(), rootClaimId: randomUUID(),
};

function frame(value: unknown): Buffer {
    const body = Buffer.isBuffer(value) ? value : Buffer.from(JSON.stringify(value));
    const header = Buffer.alloc(4);
    header.writeUInt32LE(body.length);
    return Buffer.concat([header, body]);
}

function frames(stream: NodeJS.ReadableStream) {
    const iterator = stream[Symbol.asyncIterator]();
    let buffered = Buffer.alloc(0);
    async function read(count: number) {
        while (buffered.length < count) {
            const next = await iterator.next();
            if (next.done) throw new Error("Control stream closed before response");
            buffered = Buffer.concat([buffered, Buffer.from(next.value)]);
        }
        const result = buffered.subarray(0, count);
        buffered = buffered.subarray(count);
        return result;
    }
    return async () => {
        const size = (await read(4)).readUInt32LE();
        assert.ok(size > 0 && size <= 1024 * 1024);
        return read(size);
    };
}

async function workspace(t: TestContext) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-root-control-"));
    const child: ChildProcessWithoutNullStreams = spawn(process.execPath, [bootstrap], { windowsHide: true });
    const exit = once(child, "exit");
    let stderr = "";
    child.stderr.on("data", chunk => { stderr += String(chunk); });
    const read = frames(child.stdout);
    const claimId = randomUUID();
    child.stdin.write(frame({ protocolVersion: 1, owner: binding, claimId, nonce: "a".repeat(64),
        expectedPid: child.pid, rootPath: directory, create: true }));
    const ack = JSON.parse((await read()).toString());
    assert.equal(ack.claimId, claimId);
    t.after(async () => {
        child.stdin.end();
        if (child.exitCode === null) child.kill();
        await exit;
        rmSync(directory, { recursive: true, force: true });
    });
    return {
        child, claimId, stderr: () => stderr,
        exchange: async (request: unknown) => { child.stdin.write(frame(request)); return JSON.parse((await read()).toString()); },
    };
}

test("AP12.04 a workspace accepts root control attachment without requiring a terminal", { timeout: 10_000 }, async t => {
    const runtime = await workspace(t);
    assert.deepEqual(await runtime.exchange({ name: "root.attach", endpoint: "root-control-unused",
        launchKey: randomBytes(32).toString("hex"), workspaceClaimId: runtime.claimId }), { result: null });
    assert.equal(runtime.child.exitCode, null);
});

async function authority(t: TestContext, claimId: string, mode = "normal") {
    const endpoint = `root-drain-${randomUUID()}`;
    const key = randomBytes(32);
    const requests: Array<Record<string, unknown>> = [];
    const sockets = new Set<Socket>();
    const faults: unknown[] = [];
    let intent: RootDrainIntent | undefined;
    const server = createServer(socket => {
        sockets.add(socket);
        socket.on("error", () => undefined);
        socket.on("close", () => sockets.delete(socket));
        void (async () => {
            const read = frames(socket);
            const challenge = await read();
            assert.equal(challenge.length, 32);
            socket.write(frame(mode === "wrong-proof" ? Buffer.alloc(32) : createHmac("sha256", key).update(challenge).digest()));
            if (mode === "wrong-proof") {
                socket.on("data", data => requests.push({ unexpected: data.toString("hex") }));
                return;
            }
            const request = JSON.parse((await read()).toString()) as Record<string, unknown>;
            requests.push(request);
            assert.deepEqual(Object.keys(request).sort(), ["authorityEpoch", "authorityId", "name", "nonce", "operationId", "owner", "protocolVersion", "workspaceClaimId"]);
            assert.equal(request.nonce, challenge.toString("hex"));
            assert.deepEqual(request.owner, binding);
            assert.equal(request.workspaceClaimId, claimId);
            if (request.name === "root.beginDrain" && !intent) {
                intent = { schemaVersion: 1, owner: structuredClone(binding), operationId: request.operationId as string,
                    workspaceClaimId: claimId, state: "draining", processClaimIds: [claimId], terminalTargets: [], resourceClaimIds: [] };
                if (mode === "drop-begin") { socket.destroy(); return; }
            }
            if (mode === "oversize") { const header = Buffer.alloc(4); header.writeUInt32LE(1024 * 1024 + 1); socket.end(header); return; }
            const result = intent && intent.operationId === request.operationId ? structuredClone(intent) : null;
            const response: Record<string, unknown> = { protocolVersion: 1, nonce: request.nonce, operationId: request.operationId,
                result, error: result ? null : "OperationConflict" };
            if (mode === "wrong-nonce") response.nonce = "b".repeat(64);
            if (mode === "wrong-operation") response.operationId = randomUUID();
            if (mode === "extra-envelope") response.extra = true;
            if (mode === "extra-intent" && result) Object.assign(result, { stopped: true });
            if (mode === "wrong-root" && result) result.owner.rootId = randomUUID();
            if (mode === "wrong-epoch" && result) result.owner.authorityEpoch = randomUUID();
            if (mode === "wrong-claim" && result) result.workspaceClaimId = randomUUID();
            if (mode === "duplicates" && result) result.processClaimIds.push(claimId);
            socket.end(frame(response));
        })().catch(error => { if (!socket.destroyed) faults.push(error); socket.destroy(); });
    });
    server.listen(`\\\\.\\pipe\\${endpoint}`);
    await once(server, "listening");
    t.after(async () => {
        for (const socket of sockets) socket.destroy();
        await new Promise<void>(resolve => server.close(() => resolve()));
        assert.deepEqual(faults, []);
    });
    return { requests, attach: { name: "root.attach", endpoint, launchKey: key.toString("hex"), workspaceClaimId: claimId },
        intent: () => structuredClone(intent) };
}

test("AP12.04 root controls prove the Host and query a dropped begin reply without resending", { timeout: 10_000 }, async t => {
    const runtime = await workspace(t);
    const host = await authority(t, runtime.claimId, "drop-begin");
    assert.deepEqual(await runtime.exchange(host.attach), { result: null });
    const operationId = randomUUID();
    assert.deepEqual(await runtime.exchange({ name: "root.beginDrain", operationId }), { error: "HostAuthorityUnavailable" });
    assert.deepEqual(host.requests.map(request => request.name), ["root.beginDrain"]);
    const query = await runtime.exchange({ name: "root.queryDrain", operationId });
    assert.deepEqual(query, { result: host.intent() });
    assert.deepEqual(host.requests.map(request => request.name), ["root.beginDrain", "root.queryDrain"]);
    assert.ok(query.result);
    assert.equal(query.result.state, "draining");
    assert.equal(runtime.child.exitCode, null);
    assert.deepEqual(await runtime.exchange({ name: "root.queryDrain", operationId: randomUUID() }), { error: "OperationConflict" });
});

for (const order of ["root-first", "terminal-first"]) {
    test(`AP12.04 inherited root and legacy terminal attachments support ${order}`, { timeout: 10_000 }, async t => {
        const runtime = await workspace(t);
        const host = await authority(t, runtime.claimId);
        const terminal = { endpoint: "unused-terminal", launchKey: randomBytes(32).toString("hex"),
            target: { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration, terminalId: randomUUID(), terminalGeneration: 1, processClaimId: randomUUID() },
            writer: { id: randomUUID(), epoch: 1, clientId: randomUUID() }, lastInputSequence: 0, resizeRevision: 0, inputFrozen: false,
            scopeId: "native-test", actor: "fixture-operator", grantVersion: 1, approvedEpoch: 1,
            definitionDigest: "a".repeat(64), configurationDigest: "b".repeat(64) };
        for (const attach of order === "root-first" ? [host.attach, terminal] : [terminal, host.attach]) {
            assert.deepEqual(await runtime.exchange(attach), { result: null });
        }
        const operationId = randomUUID();
        assert.deepEqual(await runtime.exchange({ name: "root.beginDrain", operationId }), { result: host.intent() });
        assert.deepEqual(await runtime.exchange({ name: "root.queryDrain", operationId }), { result: host.intent() });
        assert.deepEqual(await runtime.exchange(host.attach), { error: "OperationConflict" });
    });
}

test("AP12.04 malformed attachment and requests cannot send any root command", async t => {
    const claim = randomUUID();
    const host = await authority(t, claim);
    assert.throws(() => bindRootControl({ ...host.attach, workspaceClaimId: randomUUID() }, binding, claim), { code: "OwnerIdentityMismatch" });
    assert.throws(() => bindRootControl({ ...host.attach, extra: true }, binding, claim), { code: "InvalidContract" });
    const control = bindRootControl(host.attach, binding, claim);
    t.after(() => control.dispose());
    for (const request of [null, {}, { name: "root.beginDrain", operationId: "invalid" },
        { name: "root.beginDrain", operationId: randomUUID(), owner: binding }, { name: "root.stop", operationId: randomUUID() }]) {
        await assert.rejects(control.dispatch(request), { code: "InvalidContract" });
    }
    assert.equal(host.requests.length, 0);
    control.dispose();
    await assert.rejects(control.dispatch({ name: "root.beginDrain", operationId: randomUUID() }), { code: "HostAuthorityUnavailable" });
});

test("AP12.04 wrong launch proof discloses no root command", async t => {
    const claim = randomUUID();
    const host = await authority(t, claim, "wrong-proof");
    const control = bindRootControl(host.attach, binding, claim);
    t.after(() => control.dispose());
    await assert.rejects(control.dispatch({ name: "root.beginDrain", operationId: randomUUID() }), { code: "OwnerIdentityMismatch" });
    assert.equal(host.requests.length, 0);
});

for (const [mode, code] of [["wrong-nonce", "OwnerIdentityMismatch"], ["wrong-operation", "OwnerIdentityMismatch"],
    ["wrong-root", "OwnerIdentityMismatch"], ["wrong-epoch", "OwnerIdentityMismatch"], ["wrong-claim", "OwnerIdentityMismatch"],
    ["extra-envelope", "InvalidContract"], ["extra-intent", "InvalidContract"], ["duplicates", "InvalidContract"], ["oversize", "FrameTooLarge"]]) {
    test(`AP12.04 root response rejects ${mode} without retry`, async t => {
        const claim = randomUUID();
        const host = await authority(t, claim, mode);
        const control = bindRootControl(host.attach, binding, claim);
        t.after(() => control.dispose());
        await assert.rejects(control.dispatch({ name: "root.beginDrain", operationId: randomUUID() }), { code });
        assert.equal(host.requests.length, 1);
    });
}

test("AP12.04 frozen root intent validates sorted identities, terminal ownership and detached output", () => {
    const claim = randomUUID();
    const terminalClaim = randomUUID();
    const operationId = randomUUID();
    const intent: RootDrainIntent = { schemaVersion: 1, owner: structuredClone(binding), operationId, workspaceClaimId: claim,
        state: "draining", processClaimIds: [claim, terminalClaim].sort(), resourceClaimIds: [randomUUID()], terminalTargets: [
            { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration, terminalId: randomUUID(), terminalGeneration: 1, processClaimId: terminalClaim }] };
    const checked = checkedRootDrainIntent(intent, binding, claim, operationId);
    checked.processClaimIds.length = 0;
    assert.equal(intent.processClaimIds.length, 2);
    assert.throws(() => checkedRootDrainIntent({ ...intent, processClaimIds: [...intent.processClaimIds].reverse() }, binding, claim, operationId), { code: "InvalidContract" });
    assert.throws(() => checkedRootDrainIntent({ ...intent, processClaimIds: [terminalClaim] }, binding, claim, operationId), { code: "InvalidContract" });
    assert.throws(() => checkedRootDrainIntent({ ...intent, terminalTargets: [intent.terminalTargets[0], intent.terminalTargets[0]] }, binding, claim, operationId), { code: "InvalidContract" });
    assert.throws(() => checkedRootDrainIntent({ ...intent, terminalTargets: [{ ...intent.terminalTargets[0], rootId: randomUUID() }] }, binding, claim, operationId), { code: "OwnerIdentityMismatch" });
});
