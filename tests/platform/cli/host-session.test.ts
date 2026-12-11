// F11：CLI 会话附着只经 Host 原生客户端；owner 发现、参数映射、结构化错误和回执校验都有回归。
// 管道对端身份验证由 Host 原生 SessionAttachClient 完成（见 RootDrainControlChecks 的 F11 检查）。

import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { randomUUID } from "node:crypto";
import process from "node:process";
import { attachHostSession, findHostOwner } from "../../../apps/cli/src/host-session.mjs";

const helper = `
const fs = require("node:fs");
const [log, result] = process.argv.slice(1);
fs.writeFileSync(log, JSON.stringify(process.argv.slice(3)));
process.stdout.write(fs.readFileSync(result, "utf8"));
`;

function scenario(t: TestContext, owner = descriptor()) {
    const root = mkdtempSync(join(tmpdir(), "chipdeck-host-session-"));
    const cwd = join(root, "nested", "deeper");
    mkdirSync(cwd, { recursive: true });
    writeFileSync(join(root, ".chipdeck-owner.json"), JSON.stringify(owner));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    return { root, cwd, owner };
}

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

function fakeHost(root: string, result: unknown) {
    const log = join(root, "helper.json");
    const reply = join(root, "reply.json");
    writeFileSync(reply, JSON.stringify(result));
    return {
        read: () => JSON.parse(readFileSync(log, "utf8")) as string[],
        options: { hostExecutable: process.execPath, hostArguments: ["-e", helper, log, reply] },
    };
}

test("F11 CLI discovers the owner file and invokes the native Host client", async (t) => {
    const { root, cwd, owner } = scenario(t);
    const sessionId = randomUUID();
    const projectId = randomUUID();
    const targetId = randomUUID();
    const found = findHostOwner(cwd);
    assert.equal(found.path, join(root, ".chipdeck-owner.json"));
    assert.equal(found.descriptor.hostClaimId, owner.hostClaimId);
    const host = fakeHost(root, { result: { sessionId, created: true, snapshot: { sessionId, phase: "idle" } } });
    const result = await attachHostSession({ cwd, sessionId, create: true, projectId, targetId, ...host.options });
    assert.deepEqual(host.read(), ["session", "attach", "--owner", found.path, "--session-id", sessionId,
        "--create", "--project-id", projectId, "--target-id", targetId]);
    assert.equal(result.sessionId, sessionId);
    assert.equal(result.created, true);
    assert.equal(result.snapshot.phase, "idle");
});

test("F11 CLI refuses a missing owner descriptor and an unavailable Host client", async (t) => {
    const directory = mkdtempSync(join(tmpdir(), "chipdeck-host-session-"));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    assert.throws(() => findHostOwner(directory), { code: "HostAuthorityUnavailable" });
    writeFileSync(join(directory, ".chipdeck-owner.json"), "{}");
    await assert.rejects(attachHostSession({ cwd: directory, sessionId: randomUUID(),
        hostExecutable: join(directory, "missing-host.exe") }), { code: "HostAuthorityUnavailable" });
});

test("F11 CLI preserves proven pre-send refusal codes and rejects malformed output", async (t) => {
    const { root, cwd } = scenario(t);
    const first = fakeHost(root, { error: "InvalidInput", hostMayHaveMutated: false });
    await assert.rejects(attachHostSession({ cwd, sessionId: randomUUID(), ...first.options }), { code: "InvalidInput" });
    const badReply = join(root, "bad.json");
    writeFileSync(badReply, "not-json");
    await assert.rejects(attachHostSession({ cwd, sessionId: randomUUID(), hostExecutable: process.execPath,
        hostArguments: ["-e", "process.stdout.write('not-json')", badReply] }), { code: "ResultUnknown" });
});

test("F11 CLI treats only proven pre-send refusals as safe", async (t) => {
    const { root, cwd } = scenario(t);
    const uncertain = fakeHost(root, { error: "SessionAttachUncertain", hostMayHaveMutated: true });
    await assert.rejects(attachHostSession({ cwd, sessionId: randomUUID(), create: true, ...uncertain.options }),
        { code: "ResultUnknown" });
    const preSend = fakeHost(root, { error: "HostAuthorityUnavailable", hostMayHaveMutated: false });
    await assert.rejects(attachHostSession({ cwd, sessionId: randomUUID(), create: true, ...preSend.options }),
        { code: "HostAuthorityUnavailable" });
    const legacy = fakeHost(root, { error: "InvalidInput" });
    await assert.rejects(attachHostSession({ cwd, sessionId: randomUUID(), ...legacy.options }),
        { code: "ResultUnknown" });
});

test("F11 CLI rejects a reply that does not bind the requested session", async (t) => {
    const { root, cwd } = scenario(t);
    const sessionId = randomUUID();
    const host = fakeHost(root, { result: { sessionId: randomUUID(), created: true, snapshot: { phase: "idle" } } });
    await assert.rejects(attachHostSession({ cwd, sessionId, create: true, ...host.options }), { code: "ResultUnknown" });
});
