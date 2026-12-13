// F11：CLI 会话附着只经 Host 原生客户端；owner 发现、参数映射、结构化错误和回执校验都有回归。
// 管道对端身份验证由 Host 原生 SessionAttachClient 完成（见 RootDrainControlChecks 的 F11 检查）。

import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { randomUUID } from "node:crypto";
import process from "node:process";
import {
    attachHostSession, findHostOwner, queryHostSession, queryHostSessionState, submitHostPrompt,
} from "../../../apps/cli/src/host-session.mjs";
import { ChipdeckError } from "../../../apps/cli/src/errors.mjs";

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

test("F11 CLI queries an authoritative snapshot without creating", async (t) => {
    const { root, cwd } = scenario(t);
    const sessionId = randomUUID();
    const snapshot = {
        sessionId, revision: 3, phase: "idle",
        cursor: { streamId: randomUUID(), streamEpoch: randomUUID(), sequence: 3 },
    };
    const host = fakeHost(root, { result: snapshot });
    const result = await queryHostSession({ cwd, sessionId, pageSize: 64, ...host.options });
    assert.deepEqual(host.read(), ["session", "status", "--owner", join(root, ".chipdeck-owner.json"),
        "--session-id", sessionId, "--page-size", "64"]);
    assert.equal(result.revision, 3);
    assert.equal(result.phase, "idle");
    await assert.rejects(queryHostSession({ cwd, sessionId, pageSize: 65, ...host.options }),
        { code: "InvalidInput" });
});

test("F11 CLI probes with the non-writing state projection", async (t) => {
    const { root, cwd } = scenario(t);
    const sessionId = randomUUID();
    const host = fakeHost(root, { result: { sessionId, revision: 4, phase: "idle" } });
    const result = await queryHostSessionState({ cwd, sessionId, ...host.options });
    assert.deepEqual(host.read(), ["session", "state", "--owner", join(root, ".chipdeck-owner.json"),
        "--session-id", sessionId]);
    assert.deepEqual(result, { sessionId, revision: 4, phase: "idle" });
    const refused = fakeHost(root, { error: "InvalidInput", hostMayHaveMutated: false });
    await assert.rejects(queryHostSessionState({ cwd, sessionId, ...refused.options }), { code: "InvalidInput" });
    const incomplete = fakeHost(root, { result: { sessionId, revision: 4 } });
    await assert.rejects(queryHostSessionState({ cwd, sessionId, ...incomplete.options }),
        { code: "HostAuthorityUnavailable" });
});

test("F11 CLI reports snapshot failures without claiming a mutation", async (t) => {
    const { root, cwd } = scenario(t);
    const sessionId = randomUUID();
    const refused = fakeHost(root, { error: "InvalidInput", hostMayHaveMutated: false });
    await assert.rejects(queryHostSession({ cwd, sessionId, ...refused.options }), { code: "InvalidInput" });
    const malformed = join(root, "malformed.json");
    writeFileSync(malformed, "not-json");
    await assert.rejects(queryHostSession({ cwd, sessionId, hostExecutable: process.execPath,
        hostArguments: ["-e", "process.stdout.write('not-json')", malformed] }),
        { code: "HostAuthorityUnavailable" });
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

test("F11 CLI prompt submission falls back only on proven non-mutation", async (t) => {
    const { root, cwd } = scenario(t);
    const sessionId = randomUUID();
    const operationId = randomUUID();
    const submit = (options: Record<string, unknown>) => submitHostPrompt({
        cwd, sessionId, operationId, prompt: "hello", ...options,
    });
    const expectReject = async (options: Record<string, unknown>, code: string, mutated: boolean) => {
        await assert.rejects(submit(options), (error: unknown) => {
            assert.ok(error instanceof ChipdeckError);
            assert.equal(error.code, code);
            assert.equal(error.details?.hostMayHaveMutated, mutated);
            return true;
        });
    };

    const proven = fakeHost(root, { error: "HostAuthorityUnavailable", hostMayHaveMutated: false });
    await expectReject(proven.options, "HostAuthorityUnavailable", false);

    // A missing or true mutation flag never proves the pre-send refusal, so the
    // caller must reconcile as uncertain instead of re-running locally.
    const unflagged = fakeHost(root, { error: "HostAuthorityUnavailable" });
    await expectReject(unflagged.options, "SessionAttachUncertain", true);
    const mutated = fakeHost(root, { error: "HostAuthorityUnavailable", hostMayHaveMutated: true });
    await expectReject(mutated.options, "SessionAttachUncertain", true);
    const uncertain = fakeHost(root, { error: "SessionAttachUncertain", hostMayHaveMutated: true });
    await expectReject(uncertain.options, "SessionAttachUncertain", true);

    // The code alone never proves safety: an unexpected code without an exact
    // false flag is uncertain, while a proven refusal keeps its definite code.
    const unexpectedMutated = fakeHost(root, { error: "OperationFailed", hostMayHaveMutated: true });
    await expectReject(unexpectedMutated.options, "SessionAttachUncertain", true);
    const unexpectedUnflagged = fakeHost(root, { error: "OperationFailed" });
    await expectReject(unexpectedUnflagged.options, "SessionAttachUncertain", true);
    const definiteRefusal = fakeHost(root, { error: "InvalidInput", hostMayHaveMutated: false });
    await expectReject(definiteRefusal.options, "InvalidInput", false);

    // A helper timeout may follow a completed send, so it reconciles as
    // uncertain instead of surfacing as a bare ResultUnknown.
    await expectReject({ hostExecutable: process.execPath,
        hostArguments: ["-e", "setTimeout(() => {}, 5000);"], timeoutMs: 100 },
        "SessionAttachUncertain", true);

    // A usage exit (2) is the legacy-binary proof of failure before any exchange;
    // any other unparseable outcome may follow acceptance and stays uncertain.
    await expectReject({ hostExecutable: process.execPath, hostArguments: ["-e", "process.exit(2);"] },
        "HostAuthorityUnavailable", false);
    await expectReject({ hostExecutable: process.execPath,
        hostArguments: ["-e", "process.stdout.write('not-json'); process.exit(1);"] },
        "SessionAttachUncertain", true);
    await expectReject({ hostExecutable: process.execPath, hostArguments: ["-e", "process.exit(0);"] },
        "SessionAttachUncertain", true);
});

test("F11 CLI prompt submission returns only a receipt bound to the operation", async (t) => {
    const { root, cwd } = scenario(t);
    const sessionId = randomUUID();
    const operationId = randomUUID();
    const host = fakeHost(root, { result: { receipt: { operationId, state: "succeeded" }, resumed: false } });
    const outcome = await submitHostPrompt({ cwd, sessionId, operationId, prompt: "hello", ...host.options });
    assert.equal(outcome.receipt.state, "succeeded");
    assert.equal(outcome.resumed, false);
    const argv = host.read();
    assert.deepEqual(argv.slice(0, 8), ["session", "prompt", "--owner", join(root, ".chipdeck-owner.json"),
        "--session-id", sessionId, "--operation-id", operationId]);
    assert.equal(argv.includes("--draft-revision"), true);
    assert.equal(argv.at(-2), "--prompt-file");

    const mismatched = fakeHost(root, { result: { receipt: { operationId: randomUUID(), state: "succeeded" }, resumed: false } });
    await assert.rejects(submitHostPrompt({ cwd, sessionId, operationId, prompt: "hello", ...mismatched.options }),
        { code: "SessionAttachUncertain" });

    // A bound success receipt from a nonzero exit is contradictory evidence
    // and must not be trusted as a completed submission.
    const nonzeroExit = { hostExecutable: process.execPath, hostArguments: ["-e",
        `process.stdout.write(JSON.stringify({ result: { receipt: { operationId: "${operationId}", state: "succeeded" }, resumed: false } })); process.exit(1);`] };
    await assert.rejects(submitHostPrompt({ cwd, sessionId, operationId, prompt: "hello", ...nonzeroExit }),
        { code: "SessionAttachUncertain" });
});
