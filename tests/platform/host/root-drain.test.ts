// F06 8b: inherited bootstrap control and authenticated root pipe; isolated Node fixture only.
import assert from "node:assert/strict";
import { spawn, type ChildProcessWithoutNullStreams } from "node:child_process";
import { createHash, createHmac, randomBytes, randomUUID } from "node:crypto";
import { once } from "node:events";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, renameSync, rmSync, symlinkSync, unlinkSync, writeFileSync } from "node:fs";
import { createServer, type Socket } from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test, { type TestContext } from "node:test";
import type { DeploymentConfig, RootOwnerBinding, TerminalTarget } from "../../../packages/contracts/src/index.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import { bindRootControl, checkedRootChildStop, checkedRootDrainIntent, checkedRootWriterReady, checkedRootWriterStop, type RootChildStop, type RootDrainIntent, type RootWriterReady, type RootWriterStop } from "../../../packages/workspace-service/src/lifecycle/root-drain.ts";
import { freezeOperationRequest } from "../../../packages/workspace-service/src/operations/digests.ts";
import { OperationJournal } from "../../../packages/workspace-service/src/operations/journal.ts";
import { terminalResourceKey } from "../../../packages/workspace-service/src/operations/terminal.ts";
import { SessionService } from "../../../packages/workspace-service/src/sessions.ts";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";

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

function seedEmptySessionLedger(directory: string): void {
    const path = join(directory, "events", "sessions.sqlite");
    if (existsSync(path)) return;
    mkdirSync(join(directory, "events"), { recursive: true });
    const sessions = SessionEventStore.create(path,
        { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration });
    sessions.close();
}

async function workspace(t: TestContext, seed?: (directory: string) => void) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-root-control-"));
    seed?.(directory);
    if (seed) seedEmptySessionLedger(directory);
    const child: ChildProcessWithoutNullStreams = spawn(process.execPath, [bootstrap], { windowsHide: true });
    const exit = once(child, "exit");
    let closing: Promise<void> | undefined;
    let stderr = "";
    child.stderr.on("data", chunk => { stderr += String(chunk); });
    const read = frames(child.stdout);
    const claimId = randomUUID();
    child.stdin.write(frame({ protocolVersion: 1, owner: binding, claimId, nonce: "a".repeat(64),
        expectedPid: child.pid, rootPath: directory, create: seed === undefined }));
    const ack = JSON.parse((await read()).toString());
    assert.equal(ack.claimId, claimId);
    const stop = () => closing ??= (async () => {
        child.stdin.end();
        if (child.exitCode === null) child.kill();
        await exit;
    })();
    t.after(async () => {
        await stop();
        rmSync(directory, { recursive: true, force: true });
    });
    return {
        child, claimId, directory, stop, stderr: () => stderr,
        exchange: async (request: unknown) => { child.stdin.write(frame(request)); return JSON.parse((await read()).toString()); },
    };
}

test("AP12.04 a workspace accepts root control attachment without requiring a terminal", { timeout: 10_000 }, async t => {
    const runtime = await workspace(t);
    assert.deepEqual(await runtime.exchange({ name: "root.attach", endpoint: "root-control-unused",
        launchKey: randomBytes(32).toString("hex"), workspaceClaimId: runtime.claimId }), { result: null });
    assert.equal(existsSync(join(runtime.directory, "events", "sessions.sqlite")), true);
    assert.equal(runtime.child.exitCode, null);
});

test("F11 session.attach creates only on request and returns the durable snapshot", { timeout: 10_000 }, async t => {
    const runtime = await workspace(t);
    assert.deepEqual(await runtime.exchange({ name: "root.attach", endpoint: "root-control-unused",
        launchKey: randomBytes(32).toString("hex"), workspaceClaimId: runtime.claimId }), { result: null });
    const sessionId = randomUUID();

    assert.deepEqual(await runtime.exchange({ name: "session.attach", request: { sessionId } }),
        { error: "InvalidInput" });
    const created = await runtime.exchange({ name: "session.attach", request: { sessionId, create: true } });
    assert.equal(created.result.created, true);
    assert.equal(created.result.snapshot.sessionId, sessionId);
    assert.equal(created.result.snapshot.phase, "idle");
    assert.equal(created.result.snapshot.revision, 1);

    const again = await runtime.exchange({ name: "session.attach", request: { sessionId } });
    assert.equal(again.result.created, false);
    assert.equal(again.result.snapshot.sessionId, sessionId);
    assert.deepEqual(again.result.snapshot, created.result.snapshot);

    assert.deepEqual(await runtime.exchange({ name: "session.attach",
        request: { sessionId, ownerSid: binding.userSid } }), { error: "InvalidContract" });
    assert.equal(runtime.child.exitCode, null);
});

test("F08 deployment freezes after assembly and half-specified bindings fail closed", { timeout: 120_000 }, async t => {
    // A test-owned listener that drops every connection: the prompt path fails at
    // the model boundary deterministically, without assuming a free fixed port.
    const refusing = createServer(socket => socket.destroy());
    await new Promise<void>((resolve, reject) => {
        refusing.once("error", reject);
        refusing.listen(0, "127.0.0.1", () => resolve());
    });
    t.after(async () => { await new Promise<void>(resolve => refusing.close(() => resolve())); });
    const endpoint = `http://127.0.0.1:${(refusing.address() as { port: number }).port}/v1`;
    const model: DeploymentConfig["model"] = {
        providerId: "provider-chat", modelId: "test-model",
        baseUrl: endpoint, api: "openai-completions",
    };
    const seedDeployment = (directory: string, seededModel: DeploymentConfig["model"],
        projectRoot = join(directory, "project"), createProject = true) => {
        mkdirSync(join(directory, "sessions"), { recursive: true });
        // The deployment project root is a real directory kept disjoint from the
        // fixed <dataRoot>/sessions transcript directory.
        if (createProject) mkdirSync(projectRoot, { recursive: true });
        const seeded = WorkspaceStore.create(join(directory, "workspace.sqlite"),
            { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration, userSid: binding.userSid });
        try {
            seeded.transaction(draft => {
                draft.policies = [{
                    scopeId: "scope-f08", epoch: 1, grantVersion: 1, principals: [binding.userSid],
                    allowedCapabilities: [], allowedResourceKeys: [], revokedSources: [], revokedCapabilities: [],
                    canRead: true, canDispatch: true,
                }];
                draft.deployment = {
                    egressDestinations: [{ providerId: "provider-chat", endpointIdentity: endpoint }],
                    budgetLimitTokens: 100_000, pricingVersion: "test",
                    // Pi session storage requires an agentDir outside the project
                    // root; the fixture directory owns it so cleanup is complete.
                    agentDir: join(directory, "agent"),
                    projectRoot, model: seededModel,
                };
            });
        } finally { seeded.close(); }
    };
    const attachRoot = async (runtime: Awaited<ReturnType<typeof workspace>>) =>
        runtime.exchange({ name: "root.attach", endpoint: "root-control-unused",
            launchKey: randomBytes(32).toString("hex"), workspaceClaimId: runtime.claimId });
    const promptOf = (sessionId: string) => {
        const operationId = randomUUID();
        return {
            name: "session.prompt",
            request: {
                sessionId, operationId, prompt: "hello",
                submission: {
                    sessionId, draftId: randomUUID(), draftRevision: 0,
                    submittedContentDigest: createHash("sha256").update("hello", "utf8").digest("hex"),
                    operationId,
                },
            },
        };
    };

    // Half-specified binding: assembly fails closed, so the prompt never reaches Pi.
    {
        const runtime = await workspace(t, directory => seedDeployment(directory, { ...model, credentialRef: randomUUID() }));
        assert.deepEqual(await attachRoot(runtime), { result: null });
        const sessionId = randomUUID();
        const attached = await runtime.exchange({ name: "session.attach", request: { sessionId, create: true } });
        assert.equal(attached.result.created, true, "stub attach still succeeds without assembly");
        assert.deepEqual(await runtime.exchange(promptOf(sessionId)), { error: "HostAuthorityUnavailable" });
    }

    // Configure validation: the project root is a required absolute path that
    // may neither contain nor sit inside the fixed <dataRoot>/sessions store.
    {
        const runtime = await workspace(t);
        assert.deepEqual(await attachRoot(runtime), { result: null });
        mkdirSync(join(runtime.directory, "project"), { recursive: true });
        const configure = (overrides: Record<string, unknown>) => runtime.exchange({
            name: "deployment.configure",
            request: {
                egressDestinations: [{ providerId: "provider-chat", endpointIdentity: endpoint }],
                budgetLimitTokens: 100_000, pricingVersion: "test", agentDir: join(runtime.directory, "agent"),
                projectRoot: join(runtime.directory, "project"), model, ...overrides,
            },
        });
        assert.deepEqual(await configure({ projectRoot: "relative/project" }), { error: "InvalidInput" });
        assert.deepEqual(await configure({ projectRoot: join(runtime.directory, "sessions") }), { error: "InvalidInput" });
        assert.deepEqual(await configure({ projectRoot: join(runtime.directory, "sessions", "nested") }),
            { error: "InvalidInput" });
        assert.deepEqual(await configure({ projectRoot: runtime.directory }), { error: "InvalidInput" });
        assert.deepEqual(await configure({ projectRoot: undefined }), { error: "InvalidContract" });
        const accepted = await configure({});
        assert.equal(accepted.result.projectRoot, join(runtime.directory, "project"));
    }

    // An unusable absolute projectRoot must not freeze the deployment: assembly
    // fails closed to the stub, and a corrected configure is still accepted.
    {
        const runtime = await workspace(t,
            directory => seedDeployment(directory, model, join(directory, "missing-project"), false));
        assert.deepEqual(await attachRoot(runtime), { result: null });
        const stubSession = randomUUID();
        const stub = await runtime.exchange({ name: "session.attach", request: { sessionId: stubSession, create: true } });
        assert.equal(stub.result.created, true, "an unusable projectRoot leaves the stub attach path");
        assert.deepEqual(await runtime.exchange(promptOf(stubSession)), { error: "HostAuthorityUnavailable" });
        mkdirSync(join(runtime.directory, "project"), { recursive: true });
        const corrected = await runtime.exchange({
            name: "deployment.configure",
            request: {
                egressDestinations: [{ providerId: "provider-chat", endpointIdentity: endpoint }],
                budgetLimitTokens: 100_000, pricingVersion: "test",
                agentDir: join(runtime.directory, "agent"), projectRoot: join(runtime.directory, "project"),
                model,
            },
        });
        assert.equal(corrected.result.projectRoot, join(runtime.directory, "project"),
            "a failed assembly must not freeze the deployment");
        const liveSession = randomUUID();
        const attached = await runtime.exchange({ name: "session.attach", request: { sessionId: liveSession, create: true } });
        assert.equal(attached.result.created, true, "the corrected deployment assembles the real Pi runtime");
        const outcome = await runtime.exchange(promptOf(liveSession));
        assert.equal(outcome.result.receipt.state, "failed", "the corrected deployment reaches the model boundary");
    }

    // Assembled ambient runtime: later deployment changes are rejected, and the
    // assembled runtime keeps serving under the frozen configuration.
    {
        const runtime = await workspace(t, directory => seedDeployment(directory, model));
        assert.deepEqual(await attachRoot(runtime), { result: null });
        const sessionId = randomUUID();
        const attached = await runtime.exchange({ name: "session.attach", request: { sessionId, create: true } });
        // Product assembly creates the real Pi session: the project root is the
        // deployment binding while transcripts stay in <dataRoot>/sessions.
        assert.equal(attached.result.created, true, "product assembly creates the real Pi session");
        assert.equal(attached.result.snapshot.sessionId, sessionId);
        const reconfigured = await runtime.exchange({
            name: "deployment.configure",
            request: {
                egressDestinations: [{ providerId: "provider-chat", endpointIdentity: endpoint }],
                budgetLimitTokens: 100_000, pricingVersion: "test",
                agentDir: join(runtime.directory, "agent"), projectRoot: join(runtime.directory, "project"),
                model: { ...model, credentialRef: randomUUID(), credentialBindingRevision: 1 },
            },
        });
        assert.deepEqual(reconfigured, { error: "OperationConflict" });
        // The frozen runtime serves the prompt and fails the turn at the unreachable
        // endpoint without an error frame.
        const prompt = promptOf(sessionId);
        const outcome = await runtime.exchange(prompt);
        assert.equal(outcome.result.receipt.operationId, prompt.request.operationId);
        assert.equal(outcome.result.receipt.state, "failed");
        assert.equal(outcome.result.receipt.error.code, "ProviderInterrupted");
    }

    // A junction at the fixed transcript directory must never redirect Pi writes
    // outside the data root, even when backup binding is absent.
    {
        const external = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-pi-escape-"));
        t.after(() => rmSync(external, { recursive: true, force: true }));
        const runtime = await workspace(t, directory => {
            seedDeployment(directory, model);
            rmSync(join(directory, "sessions"), { recursive: true, force: true });
            symlinkSync(external, join(directory, "sessions"), "junction");
        });
        assert.deepEqual(await attachRoot(runtime), { result: null });
        const sessionId = randomUUID();
        const attached = await runtime.exchange({ name: "session.attach", request: { sessionId, create: true } });
        assert.equal(attached.result.created, true, "a junctioned transcript store falls back to the stub attach");
        assert.deepEqual(await runtime.exchange(promptOf(sessionId)), { error: "HostAuthorityUnavailable" });
        assert.deepEqual(readdirSync(external), [], "no Pi transcript may be written outside the data root");
    }
});

test("F11 session.snapshot is read-only and rejects unknown or malformed requests", { timeout: 10_000 }, async t => {
    const runtime = await workspace(t);
    assert.deepEqual(await runtime.exchange({ name: "root.attach", endpoint: "root-control-unused",
        launchKey: randomBytes(32).toString("hex"), workspaceClaimId: runtime.claimId }), { result: null });
    const sessionId = randomUUID();
    const created = await runtime.exchange({ name: "session.attach", request: { sessionId, create: true } });

    const status = await runtime.exchange({ name: "session.snapshot", request: { sessionId, pageSize: 64 } });
    assert.deepEqual(status.result, created.result.snapshot);
    const state = await runtime.exchange({ name: "session.state", request: { sessionId } });
    assert.deepEqual(state.result, { sessionId, revision: status.result.revision, phase: status.result.phase });
    assert.deepEqual(await runtime.exchange({ name: "session.state", request: { sessionId: randomUUID() } }),
        { error: "InvalidInput" });
    assert.deepEqual(await runtime.exchange({ name: "session.state", request: { sessionId, pageSize: 1 } }),
        { error: "InvalidContract" });
    assert.deepEqual(await runtime.exchange({ name: "session.snapshot", request: { sessionId: randomUUID() } }),
        { error: "InvalidInput" });
    assert.deepEqual(await runtime.exchange({ name: "session.snapshot", request: { sessionId, pageSize: 0 } }),
        { error: "InvalidContract" });
    assert.deepEqual(await runtime.exchange({ name: "session.snapshot", request: { sessionId, create: true } }),
        { error: "InvalidContract" });
    const again = await runtime.exchange({ name: "session.attach", request: { sessionId } });
    assert.deepEqual(again.result.snapshot, status.result, "a status query must not change the session");
    assert.equal(runtime.child.exitCode, null);
});

test("AP12.04 bootstrap root.stop drives the workspace stop orchestration without faking a terminal tail", { timeout: 10_000 }, async t => {
    const runtime = await workspace(t);
    const host = await authority(t, runtime.claimId);
    assert.deepEqual(await runtime.exchange(host.attach), { result: null });
    const request = { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration };

    assert.deepEqual(await runtime.exchange({ name: "root.stop", operationId: randomUUID(),
        request: { ...request, rootId: randomUUID() } }), { error: "OwnerIdentityMismatch" });
    assert.equal(host.requests.length, 0);

    const operationId = randomUUID();
    const reply = await runtime.exchange({ name: "root.stop", operationId, request });
    assert.equal(reply.result.childStop?.state, "children-stopped");
    assert.equal(reply.result.complete, false);
    assert.ok(reply.result.unresolved.some((entry: string) => entry.startsWith("terminal:")),
        `unresolved: ${String(reply.result.unresolved)}`);
    assert.deepEqual(host.requests.map(entry => entry.name), ["root.beginDrain", "root.stopChildren"]);

    // A same-operation replay is read-only: it may query, but never begins or stops anything again.
    assert.deepEqual(await runtime.exchange({ name: "root.stop", operationId, request }), reply);
    assert.deepEqual(host.requests.map(entry => entry.name), ["root.beginDrain", "root.stopChildren", "root.queryDrain"]);
    assert.equal(runtime.child.exitCode, null);
});

async function openExecutor(runtime: Awaited<ReturnType<typeof workspace>>) {
    const helper = join(runtime.directory, "fake-executor.cjs");
    const manifest = join(runtime.directory, "executor-manifest.json");
    writeFileSync(helper, [
        "const readline = require('node:readline');",
        "readline.createInterface({ input: process.stdin }).on('line', line => {",
        "    const request = JSON.parse(line);",
        "    process.stdout.write(JSON.stringify({ id: request.id, ok: true, result: { alive: process.pid } }) + '\\n');",
        "});",
        "",
    ].join("\n"));
    writeFileSync(manifest, "{}\n");
    const opened = await runtime.exchange({ name: "executor.internal", request: {
        name: "executor.session.open",
        connection: { kind: "local", nodeCommand: process.execPath, helperMainPath: helper, manifestPath: manifest },
    } });
    const sessionId = opened.result.sessionId as string;
    assert.ok(typeof sessionId === "string" && sessionId.length > 0);
    const invokeStatus = () => runtime.exchange({ name: "executor.internal", request: {
        name: "executor.session.invoke", sessionId, method: "status",
        params: { remoteRoot: runtime.directory, remoteRunId: "probe-run" },
    } });
    const first = await invokeStatus();
    assert.equal(typeof first.result.alive, "number", "the opened executor session must reach its helper");
    return { invokeStatus, first };
}

test("F07 rejected root.stop leaves existing executor sessions open", { timeout: 15_000 }, async t => {
    let seededOperationId = "";
    const runtime = await workspace(t, directory => { seededOperationId = seedRunningSession(directory).operationId; });
    assert.deepEqual(await runtime.exchange({ name: "root.attach", endpoint: "root-control-unused",
        launchKey: randomBytes(32).toString("hex"), workspaceClaimId: runtime.claimId }), { result: null });
    const { invokeStatus, first } = await openExecutor(runtime);

    assert.deepEqual(await runtime.exchange({ name: "root.stop", operationId: randomUUID(),
        request: { rootId: randomUUID(), restoreGeneration: binding.restoreGeneration } }),
    { error: "OwnerIdentityMismatch" });
    assert.deepEqual(await runtime.exchange({ name: "root.stop", operationId: seededOperationId,
        request: { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration } }),
    { error: "OperationConflict" });
    assert.deepEqual(await invokeStatus(), first,
        "a rejected root.stop must not close an existing executor session");
});

test("F07 a competing root.stop cannot tear down an executor during an existing drain", { timeout: 15_000 }, async t => {
    const runtime = await workspace(t);
    const host = await authority(t, runtime.claimId);
    assert.deepEqual(await runtime.exchange(host.attach), { result: null });
    const { invokeStatus, first } = await openExecutor(runtime);
    assert.deepEqual(await runtime.exchange({ name: "root.beginDrain", operationId: randomUUID() }), { result: host.intent() });
    assert.deepEqual(await invokeStatus(), first);
    assert.deepEqual(await runtime.exchange({ name: "root.stop", operationId: randomUUID(),
        request: { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration } }), { error: "OperationConflict" });
    assert.deepEqual(host.requests.map(entry => entry.name), ["root.beginDrain"]);
    assert.deepEqual(await invokeStatus(), first);
});

test("F07 root.stop preserves executors when only the Host knows a competing drain", { timeout: 15_000 }, async t => {
    const runtime = await workspace(t);
    const host = await authority(t, runtime.claimId, "drop-begin");
    assert.deepEqual(await runtime.exchange(host.attach), { result: null });
    const { invokeStatus, first } = await openExecutor(runtime);
    const original = randomUUID();
    assert.deepEqual(await runtime.exchange({ name: "root.beginDrain", operationId: original }), { error: "HostAuthorityUnavailable" });
    assert.equal(host.intent()?.operationId, original);
    const rejected = await runtime.exchange({ name: "root.stop", operationId: randomUUID(),
        request: { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration } });
    assert.deepEqual(rejected.result.errors, ["OperationConflict"]);
    assert.equal(rejected.result.complete, false);
    assert.deepEqual(await invokeStatus(), first);
});

test("F07 root.stop closes executors after a lost Host reply is confirmed by query", { timeout: 15_000 }, async t => {
    const runtime = await workspace(t);
    const host = await authority(t, runtime.claimId, "drop-begin");
    assert.deepEqual(await runtime.exchange(host.attach), { result: null });
    const { invokeStatus } = await openExecutor(runtime);
    const reply = await runtime.exchange({ name: "root.stop", operationId: randomUUID(),
        request: { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration } });
    assert.deepEqual(reply.result.reconciled, ["beginDrain"]);
    assert.deepEqual(host.requests.map(entry => entry.name), ["root.beginDrain", "root.queryDrain", "root.stopChildren"]);
    assert.deepEqual(await invokeStatus(), { error: "InvalidContract" });
});

for (const replay of [false, true]) {
    test(`F07 ${replay ? "replayed" : "conflicting"} root.stop leaves a recovery executor alive`, { timeout: 15_000 }, async t => {
        const runtime = await workspace(t);
        const host = await authority(t, runtime.claimId);
        assert.deepEqual(await runtime.exchange(host.attach), { result: null });
        const initial = await openExecutor(runtime);
        const stop = { name: "root.stop", operationId: randomUUID(),
            request: { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration } };
        const reply = await runtime.exchange(stop);
        assert.equal(reply.result.complete, false);
        assert.deepEqual(await initial.invokeStatus(), { error: "InvalidContract" }, "first admission closes existing executors");
        const recovery = await openExecutor(runtime);
        const next = await runtime.exchange(replay ? stop : { ...stop, operationId: randomUUID() });
        assert.deepEqual(next, replay ? reply : { error: "OperationConflict" });
        assert.deepEqual(host.requests.map(entry => entry.name),
            ["root.beginDrain", "root.stopChildren", ...(replay ? ["root.queryDrain"] : [])]);
        assert.deepEqual(await recovery.invokeStatus(), recovery.first);
    });
}

function seedRunningSession(directory: string): { sessionId: string; operationId: string } {
    const storeBinding = { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration };
    const workspace = WorkspaceStore.create(join(directory, "workspace.sqlite"), storeBinding);
    workspace.close();
    mkdirSync(join(directory, "events"));
    const sessions = SessionEventStore.create(join(directory, "events", "sessions.sqlite"), storeBinding);
    try {
        const service = new SessionService(sessions, {
            start: () => new Promise<never>(() => undefined),
            cancel: async () => undefined,
        });
        const sessionId = randomUUID();
        service.open(sessionId);
        const operationId = randomUUID();
        void service.submit({
            sessionId, operationId, prompt: "recover unowned work",
            submission: { sessionId, operationId, draftId: randomUUID(), draftRevision: 1,
                submittedContentDigest: "a".repeat(64) },
        });
        assert.equal(sessions.inspect(sessionId).phase, "running");
        return { sessionId, operationId };
    } finally { sessions.close(); }
}

test("F07 product owner freezes an unowned running session before the Host acknowledges startup", { timeout: 10_000 }, async t => {
    let sessionId = "";
    const runtime = await workspace(t, directory => { sessionId = seedRunningSession(directory).sessionId; });
    await runtime.stop();
    const storeBinding = { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration };
    const sessions = SessionEventStore.open(join(runtime.directory, "events", "sessions.sqlite"), storeBinding);
    try {
        const state = sessions.inspect(sessionId);
        assert.equal(state.phase, "interrupted");
        assert.equal(state.inputAccepting, false);
    } finally { sessions.close(); }
});

test("F07 product startup refuses an initialized root whose session ledger is missing without recreating it", { timeout: 10_000 }, async t => {
    const first = await workspace(t);
    await first.stop();
    const ledger = join(first.directory, "events", "sessions.sqlite");
    rmSync(ledger);

    const child = spawn(process.execPath, [bootstrap], { windowsHide: true });
    const exit = once(child, "exit");
    let stderr = "";
    const stdout: Buffer[] = [];
    child.stderr.on("data", chunk => { stderr += String(chunk); });
    child.stdout.on("data", chunk => { stdout.push(Buffer.from(chunk)); });
    t.after(() => { if (child.exitCode === null) child.kill(); });
    child.stdin.write(frame({ protocolVersion: 1, owner: binding, claimId: randomUUID(), nonce: "b".repeat(64),
        expectedPid: child.pid, rootPath: first.directory, create: false }));

    const [code] = await exit;
    assert.equal(code, 4);
    assert.match(stderr, /StorageUnavailable/u);
    assert.equal(stdout.length, 0);
    assert.equal(existsSync(ledger), false);
});

test("F07 product startup rejects a junctioned session ledger before recovery writes", { timeout: 10_000 }, async t => {
    const first = await workspace(t);
    await first.stop();
    const events = join(first.directory, "events");
    const external = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-session-escape-"));
    const outsideEvents = join(external, "events");
    renameSync(events, outsideEvents);
    symlinkSync(outsideEvents, events, "junction");
    const ledger = join(outsideEvents, "sessions.sqlite");
    const before = readFileSync(ledger);

    try {
        const child = spawn(process.execPath, [bootstrap], { windowsHide: true });
        const exit = once(child, "exit");
        let stderr = "";
        const stdout: Buffer[] = [];
        child.stderr.on("data", chunk => { stderr += String(chunk); });
        child.stdout.on("data", chunk => { stdout.push(Buffer.from(chunk)); });
        t.after(() => { if (child.exitCode === null) child.kill(); });
        child.stdin.write(frame({ protocolVersion: 1, owner: binding, claimId: randomUUID(), nonce: "c".repeat(64),
            expectedPid: child.pid, rootPath: first.directory, create: false }));

        const [code] = await exit;
        assert.equal(code, 4);
        assert.match(stderr, /OwnerIdentityMismatch/u);
        assert.equal(stdout.length, 0);
        assert.deepEqual(readFileSync(ledger), before);
    } finally {
        unlinkSync(events);
        rmSync(external, { recursive: true, force: true });
    }
});

test("F07 product startup refuses a dangling session ledger symlink without creating its target", { timeout: 10_000 }, async t => {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-session-dangling-"));
    const external = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-session-target-"));
    const link = join(directory, "events", "sessions.sqlite");
    const target = join(external, "sessions.sqlite");
    mkdirSync(join(directory, "events"));
    symlinkSync(target, link, "file");
    try {
        const child = spawn(process.execPath, [bootstrap], { windowsHide: true });
        const exit = once(child, "exit");
        let stderr = "";
        const stdout: Buffer[] = [];
        child.stderr.on("data", chunk => { stderr += String(chunk); });
        child.stdout.on("data", chunk => { stdout.push(Buffer.from(chunk)); });
        t.after(() => { if (child.exitCode === null) child.kill(); });
        child.stdin.write(frame({ protocolVersion: 1, owner: binding, claimId: randomUUID(), nonce: "d".repeat(64),
            expectedPid: child.pid, rootPath: directory, create: true }));

        const [code] = await exit;
        assert.equal(code, 4);
        assert.match(stderr, /OwnerIdentityMismatch/u);
        assert.equal(stdout.length, 0);
        assert.equal(existsSync(target), false);
    } finally {
        unlinkSync(link);
        rmSync(external, { recursive: true, force: true });
        rmSync(directory, { recursive: true, force: true });
    }
});

test("F07 product startup keeps dispatching workspace operations intact when the session binding is wrong", { timeout: 10_000 }, async t => {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-session-binding-"));
    const operationId = randomUUID();
    const storeBinding = { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration };
    const at = "2026-12-09T12:00:00.000Z";
    const target: TerminalTarget = { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration,
        terminalId: randomUUID(), terminalGeneration: 1, processClaimId: randomUUID() };
    const workspace = WorkspaceStore.create(join(directory, "workspace.sqlite"), storeBinding);
    try {
        const request = freezeOperationRequest({ operationId,
            intent: { name: "terminal.write", parameters: { writerLeaseId: randomUUID(), byteLength: 5 },
                resourceKeys: [terminalResourceKey(target)], contentDigest: "c".repeat(64), definitionDigest: "a".repeat(64),
                configurationDigest: "b".repeat(64), preconditions: { writerLeaseEpoch: 1, inputSequence: 1 } },
            authorizationBinding: { kind: "scope-grant", scopeId: "native-test", grantVersion: 1, approvedEpoch: 1 } });
        workspace.transaction(state => {
            state.policies.push({ scopeId: "native-test", epoch: 1, grantVersion: 1,
                principals: ["fixture-operator"], allowedCapabilities: ["terminal.write"],
                allowedResourceKeys: [terminalResourceKey(target)], revokedSources: [], revokedCapabilities: [],
                canRead: true, canDispatch: true });
            OperationJournal.prepare(state, request, "native-test", "fixture-operator", at);
        });
        workspace.transaction(state => OperationJournal.authorize(state.operations[0], at));
        workspace.transaction(state => OperationJournal.admit(state, state.operations[0], {
            operationId, requestDigest: request.requestDigest,
            currentPolicyEpochs: { "native-test": 1 }, allow: true, reason: "allowed", checkedAt: at }));
    } finally { workspace.close(); }

    mkdirSync(join(directory, "events"));
    const wrong = SessionEventStore.create(join(directory, "events", "sessions.sqlite"),
        { rootId: randomUUID(), restoreGeneration: randomUUID() });
    wrong.close();
    try {
        const child = spawn(process.execPath, [bootstrap], { windowsHide: true });
        const exit = once(child, "exit");
        let stderr = "";
        const stdout: Buffer[] = [];
        child.stderr.on("data", chunk => { stderr += String(chunk); });
        child.stdout.on("data", chunk => { stdout.push(Buffer.from(chunk)); });
        t.after(() => { if (child.exitCode === null) child.kill(); });
        child.stdin.write(frame({ protocolVersion: 1, owner: binding, claimId: randomUUID(), nonce: "e".repeat(64),
            expectedPid: child.pid, rootPath: directory, create: false }));

        const [code] = await exit;
        assert.equal(code, 4);
        assert.match(stderr, /StateCorrupt/u);
        assert.equal(stdout.length, 0);

        const reopened = WorkspaceStore.open(join(directory, "workspace.sqlite"), storeBinding);
        try {
            assert.equal(OperationJournal.find(reopened.read(), operationId)?.phase, "dispatching");
        } finally { reopened.close(); }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

async function authority(t: TestContext, claimId: string, mode = "normal") {
    const endpoint = `root-drain-${randomUUID()}`;
    const key = randomBytes(32);
    const requests: Array<Record<string, unknown>> = [];
    const sockets = new Set<Socket>();
    const faults: unknown[] = [];
    const childClaimId = randomUUID();
    const childTarget = { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration,
        terminalId: randomUUID(), terminalGeneration: 1, processClaimId: childClaimId };
    let intent: RootDrainIntent | undefined;
    let receipt: RootChildStop | undefined;
    let writerReceipt: RootWriterStop | undefined;
    let stopEffects = 0;
    let writerStopEffects = 0;
    let closeGap: (() => void) | undefined;
    const gap = mode === "rearm" ? new Promise<void>(resolve => { closeGap = resolve; }) : Promise.resolve();
    let rearmTimer: NodeJS.Timeout | undefined;
    const stopChildren = (): RootChildStop => {
        if (!receipt) {
            stopEffects++;
            receipt = { schemaVersion: 1, state: "children-stopped", stoppedProcessClaimIds: [childClaimId],
                unresolvedProcessClaimIds: [], stoppedTerminalTargets: [structuredClone(childTarget)],
                unresolvedTerminalTargets: [], processRecordError: null };
            if (intent) intent.childStop = structuredClone(receipt);
        }
        return structuredClone(receipt);
    };
    const stopWriter = (): RootWriterStop => {
        if (!writerReceipt) {
            writerStopEffects++;
            writerReceipt = { schemaVersion: 1, state: "writer-stopped", writerClaimId: claimId, parentExited: true,
                exitCode: 0, jobEmpty: true, fenceError: null, processRecordError: null };
            if (intent) intent.writerStop = structuredClone(writerReceipt);
        }
        return structuredClone(writerReceipt);
    };
    const tamperChildStop = (value: RootChildStop): RootChildStop => {
        if (mode === "child-swap") return { ...value, stoppedProcessClaimIds: [claimId], unresolvedProcessClaimIds: [] };
        if (mode === "child-state") return { ...value, state: "children-unresolved" };
        if (mode === "child-error") return { ...value, processRecordError: "StorageWriteFailed" };
        if (mode === "child-partition") return { ...value, stoppedProcessClaimIds: [], unresolvedProcessClaimIds: [] };
        if (mode === "child-extra") return Object.assign(value, { extra: true });
        return value;
    };
    const tamperWriterStop = (value: RootWriterStop): RootWriterStop => {
        if (mode === "writer-swap") return { ...value, writerClaimId: childClaimId };
        if (mode === "writer-state") return { ...value, state: "writer-unresolved" };
        if (mode === "writer-evidence") return { ...value, jobEmpty: false };
        if (mode === "writer-error") return { ...value, processRecordError: "StorageWriteFailed" };
        if (mode === "writer-extra") return Object.assign(value, { extra: true });
        return value;
    };
    const server = createServer(socket => {
        sockets.add(socket);
        socket.on("error", () => undefined);
        socket.on("close", () => {
            sockets.delete(socket);
            if (mode === "rearm" && requests.length === 1 && closeGap) {
                const resolve = closeGap;
                closeGap = undefined;
                server.close(() => {
                    resolve();
                    rearmTimer = setTimeout(() => server.listen(`\\\\.\\pipe\\${endpoint}`), 120);
                });
            }
        });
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
                    workspaceClaimId: claimId, state: "draining", processClaimIds: [claimId, childClaimId].sort(),
                    terminalTargets: [structuredClone(childTarget)], resourceClaimIds: [] };
                if (mode === "drop-begin") { socket.destroy(); return; }
            }
            if (mode === "oversize") { const header = Buffer.alloc(4); header.writeUInt32LE(1024 * 1024 + 1); socket.end(header); return; }
            let result: unknown = null;
            if (request.name === "root.stopChildren" && intent?.operationId === request.operationId) {
                const stopped = stopChildren();
                if (mode === "drop-stop") { socket.destroy(); return; }
                result = tamperChildStop(stopped);
            } else if (request.name === "root.queryChildren" && intent?.operationId === request.operationId) {
                result = receipt ? structuredClone(receipt) : null;
            } else if (request.name === "root.stopWriter" && intent?.operationId === request.operationId) {
                if (!intent?.childStop) {
                    result = null;
                } else {
                    const stopped = stopWriter();
                    if (mode === "drop-writer-stop") { socket.destroy(); return; }
                    result = tamperWriterStop(stopped);
                }
            } else if (request.name === "root.readyWriter" && intent?.operationId === request.operationId) {
                result = intent?.childStop?.state === "children-stopped" && !writerReceipt
                    ? { schemaVersion: 1, state: "writer-ready", writerClaimId: claimId }
                    : null;
            } else if (request.name === "root.queryWriter" && intent?.operationId === request.operationId) {
                result = writerReceipt ? structuredClone(writerReceipt) : null;
            } else {
                const drain = intent && intent.operationId === request.operationId ? structuredClone(intent) : null;
                if (mode === "extra-intent" && drain) Object.assign(drain, { stopped: true });
                if (mode === "wrong-root" && drain) drain.owner.rootId = randomUUID();
                if (mode === "wrong-epoch" && drain) drain.owner.authorityEpoch = randomUUID();
                if (mode === "wrong-claim" && drain) drain.workspaceClaimId = randomUUID();
                if (mode === "duplicates" && drain) drain.processClaimIds.push(claimId);
                result = drain;
            }
            const response: Record<string, unknown> = { protocolVersion: 1, nonce: request.nonce, operationId: request.operationId,
                result, error: result ? null : "OperationConflict" };
            if (mode === "wrong-nonce") response.nonce = "b".repeat(64);
            if (mode === "wrong-operation") response.operationId = randomUUID();
            if (mode === "extra-envelope") response.extra = true;
            socket.end(frame(response));
        })().catch(error => { if (!socket.destroyed) faults.push(error); socket.destroy(); });
    });
    server.listen(`\\\\.\\pipe\\${endpoint}`);
    await once(server, "listening");
    t.after(async () => {
        if (rearmTimer) clearTimeout(rearmTimer);
        for (const socket of sockets) socket.destroy();
        await new Promise<void>(resolve => server.close(() => resolve()));
        assert.deepEqual(faults, []);
    });
    return { requests, gap, attach: { name: "root.attach", endpoint, launchKey: key.toString("hex"), workspaceClaimId: claimId },
        intent: () => structuredClone(intent), receipt: () => structuredClone(receipt), stopEffects: () => stopEffects,
        writerReceipt: () => structuredClone(writerReceipt), writerStopEffects: () => writerStopEffects };
}

test("AP12.04 root controls prove the Host and query a dropped begin reply without resending", { timeout: 10_000 }, async t => {
    const target: TerminalTarget = { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration,
        terminalId: randomUUID(), terminalGeneration: 1, processClaimId: randomUUID() };
    const runtime = await workspace(t, directory => {
        const store = WorkspaceStore.create(join(directory, "workspace.sqlite"),
            { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration });
        try {
            store.transaction(state => state.policies.push({ scopeId: "native-test", epoch: 1, grantVersion: 1,
                principals: ["fixture-operator"], allowedCapabilities: ["terminal.write"],
                allowedResourceKeys: [terminalResourceKey(target)], revokedSources: [], revokedCapabilities: [],
                canRead: true, canDispatch: true }));
        } finally { store.close(); }
    });
    const terminal = { endpoint: "unused-terminal", launchKey: randomBytes(32).toString("hex"), target,
        writer: { id: randomUUID(), epoch: 1, clientId: randomUUID() }, lastInputSequence: 0, resizeRevision: 0, inputFrozen: false,
        scopeId: "native-test", actor: "fixture-operator", grantVersion: 1, approvedEpoch: 1,
        definitionDigest: "a".repeat(64), configurationDigest: "b".repeat(64) };
    assert.deepEqual(await runtime.exchange(terminal), { result: null });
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
    assert.equal(query.result.processClaimIds.length, 2);
    assert.ok(query.result.processClaimIds.includes(runtime.claimId));
    assert.equal(query.result.terminalTargets.length, 1);
    assert.ok(query.result.processClaimIds.includes(query.result.terminalTargets[0].processClaimId));
    assert.notEqual(query.result.terminalTargets[0].processClaimId, runtime.claimId);
    // The confirmed barrier latches the local fence: a fresh write reserves no journal row.
    assert.deepEqual(await runtime.exchange({ name: "terminal.write", operationId: randomUUID(), payload: {
        target, writerLeaseId: terminal.writer.id, writerLeaseEpoch: terminal.writer.epoch, inputSequence: 1,
        bytesDigest: createHash("sha256").update("after-drain").digest("hex"),
        bytesBase64: Buffer.from("after-drain").toString("base64") } }), { error: "ResourceBusy" });
    assert.deepEqual(host.requests.map(request => request.name), ["root.beginDrain", "root.queryDrain"]);
    assert.equal(runtime.child.exitCode, null);
    await runtime.stop();
    const reopened = WorkspaceStore.open(join(runtime.directory, "workspace.sqlite"),
        { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration });
    try { assert.equal(reopened.read().operations.length, 0); } finally { reopened.close(); }
});

for (const order of ["root-first", "terminal-first"]) {
    test(`AP12.04 inherited root and legacy terminal attachments support ${order}`, { timeout: 10_000 }, async t => {
        const target: TerminalTarget = { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration,
            terminalId: randomUUID(), terminalGeneration: 1, processClaimId: randomUUID() };
        const runtime = await workspace(t, directory => {
            const store = WorkspaceStore.create(join(directory, "workspace.sqlite"),
                { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration });
            try {
                store.transaction(state => state.policies.push({ scopeId: "native-test", epoch: 1, grantVersion: 1,
                    principals: ["fixture-operator"], allowedCapabilities: ["terminal.write"],
                    allowedResourceKeys: [terminalResourceKey(target)], revokedSources: [], revokedCapabilities: [],
                    canRead: true, canDispatch: true }));
            } finally { store.close(); }
        });
        const host = await authority(t, runtime.claimId);
        const terminal = { endpoint: "unused-terminal", launchKey: randomBytes(32).toString("hex"),
            target,
            writer: { id: randomUUID(), epoch: 1, clientId: randomUUID() }, lastInputSequence: 0, resizeRevision: 0, inputFrozen: false,
            scopeId: "native-test", actor: "fixture-operator", grantVersion: 1, approvedEpoch: 1,
            definitionDigest: "a".repeat(64), configurationDigest: "b".repeat(64) };
        for (const attach of order === "root-first" ? [host.attach, terminal] : [terminal, host.attach]) {
            assert.deepEqual(await runtime.exchange(attach), { result: null });
        }
        const operationId = randomUUID();
        assert.deepEqual(await runtime.exchange({ name: "root.beginDrain", operationId }), { result: host.intent() });
        assert.deepEqual(await runtime.exchange({ name: "root.queryDrain", operationId }), { result: host.intent() });
        const payload = { target: terminal.target, writerLeaseId: terminal.writer.id,
            writerLeaseEpoch: terminal.writer.epoch, inputSequence: 1,
            bytesDigest: createHash("sha256").update("fenced").digest("hex"),
            bytesBase64: Buffer.from("fenced").toString("base64") };
        assert.deepEqual(await runtime.exchange({ name: "terminal.write", operationId, payload }), { error: "OperationConflict" });
        assert.deepEqual(await runtime.exchange({ name: "terminal.write", operationId: randomUUID(), payload }), { error: "ResourceBusy" });
        assert.deepEqual(await runtime.exchange(host.attach), { error: "OperationConflict" });
    });
}

test("AP12.04 a drain id already in the workspace journal conflicts before the Host", { timeout: 10_000 }, async t => {
    const receiptId = randomUUID();
    const at = "2026-12-09T12:00:00.000Z";
    const target: TerminalTarget = { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration,
        terminalId: randomUUID(), terminalGeneration: 1, processClaimId: randomUUID() };
    const runtime = await workspace(t, directory => {
        const store = WorkspaceStore.create(join(directory, "workspace.sqlite"),
            { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration });
        try {
            const request = freezeOperationRequest({ operationId: receiptId,
                intent: { name: "terminal.write", parameters: { writerLeaseId: randomUUID(), byteLength: 5 },
                    resourceKeys: [terminalResourceKey(target)], contentDigest: "c".repeat(64), definitionDigest: "a".repeat(64),
                    configurationDigest: "b".repeat(64), preconditions: { writerLeaseEpoch: 1, inputSequence: 1 } },
                authorizationBinding: { kind: "scope-grant", scopeId: "native-test", grantVersion: 1, approvedEpoch: 1 } });
            store.transaction(state => {
                state.policies.push({ scopeId: "native-test", epoch: 1, grantVersion: 1,
                    principals: ["fixture-operator"], allowedCapabilities: ["terminal.write"],
                    allowedResourceKeys: [terminalResourceKey(target)], revokedSources: [], revokedCapabilities: [],
                    canRead: true, canDispatch: true });
                OperationJournal.prepare(state, request, "native-test", "fixture-operator", at);
            });
            store.transaction(state => OperationJournal.authorize(state.operations[0], at));
            store.transaction(state => OperationJournal.admit(state, state.operations[0], {
                operationId: receiptId, requestDigest: request.requestDigest,
                currentPolicyEpochs: { "native-test": 1 }, allow: true, reason: "allowed", checkedAt: at }));
            store.transaction(state => OperationJournal.result(state, state.operations[0],
                { operationId: receiptId, state: "succeeded", result: { writeResult: "written", writtenBytes: 5 } }, at));
        } finally { store.close(); }
    });
    const host = await authority(t, runtime.claimId);
    assert.deepEqual(await runtime.exchange(host.attach), { result: null });
    assert.deepEqual(await runtime.exchange({ name: "root.beginDrain", operationId: receiptId }), { error: "OperationConflict" });
    assert.equal(host.requests.length, 0);
    assert.deepEqual(await runtime.exchange({ name: "root.beginDrain", operationId: randomUUID() }), { result: host.intent() });
    assert.deepEqual(host.requests.map(request => request.name), ["root.beginDrain"]);
    assert.equal(runtime.child.exitCode, null);
});

test("AP12.04 a drain id already in a session ledger conflicts before the Host", { timeout: 10_000 }, async t => {
    let operationId = "";
    const runtime = await workspace(t, directory => { operationId = seedRunningSession(directory).operationId; });
    const host = await authority(t, runtime.claimId);
    assert.deepEqual(await runtime.exchange(host.attach), { result: null });
    assert.deepEqual(await runtime.exchange({ name: "root.beginDrain", operationId }), { error: "OperationConflict" });
    assert.equal(host.requests.length, 0);
    assert.deepEqual(await runtime.exchange({ name: "root.beginDrain", operationId: randomUUID() }), { result: host.intent() });
    assert.deepEqual(host.requests.map(request => request.name), ["root.beginDrain"]);
    assert.equal(runtime.child.exitCode, null);
});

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

test("AP12.04 root child stop receipt persists once and replays byte-identically", { timeout: 10_000 }, async t => {
    const runtime = await workspace(t);
    const host = await authority(t, runtime.claimId);
    const control = bindRootControl(host.attach, binding, runtime.claimId);
    t.after(() => control.dispose());
    const operationId = randomUUID();
    const intent = await control.dispatch({ name: "root.beginDrain", operationId }) as RootDrainIntent;
    assert.deepEqual(intent, host.intent());
    assert.equal(intent.processClaimIds.length, 2);
    assert.equal(intent.terminalTargets.length, 1);
    assert.equal(intent.childStop, undefined);
    await assert.rejects(control.dispatch({ name: "root.queryChildren", operationId }), { code: "OperationConflict" });
    assert.equal(host.stopEffects(), 0);
    const first = await control.dispatch({ name: "root.stopChildren", operationId }) as RootChildStop;
    assert.deepEqual(first, host.receipt());
    assert.equal(host.stopEffects(), 1);
    first.stoppedProcessClaimIds.length = 0;
    first.stoppedTerminalTargets.length = 0;
    const replay = await control.dispatch({ name: "root.stopChildren", operationId });
    const query = await control.dispatch({ name: "root.queryChildren", operationId });
    assert.deepEqual(replay, host.receipt());
    assert.deepEqual(query, host.receipt());
    assert.notEqual(replay, query);
    assert.equal(JSON.stringify(replay), JSON.stringify(query));
    assert.equal(host.stopEffects(), 1);
    const drain = await control.dispatch({ name: "root.queryDrain", operationId }) as RootDrainIntent;
    assert.deepEqual(drain.childStop, host.receipt());
    assert.deepEqual(host.requests.map(request => request.name),
        ["root.beginDrain", "root.queryChildren", "root.stopChildren", "root.stopChildren", "root.queryChildren", "root.queryDrain"]);
});

test("AP12.04 lost root child stop reply recovers by query only", { timeout: 10_000 }, async t => {
    const runtime = await workspace(t);
    const host = await authority(t, runtime.claimId, "drop-stop");
    const control = bindRootControl(host.attach, binding, runtime.claimId);
    t.after(() => control.dispose());
    const operationId = randomUUID();
    await control.dispatch({ name: "root.beginDrain", operationId });
    await assert.rejects(control.dispatch({ name: "root.stopChildren", operationId }), { code: "HostAuthorityUnavailable" });
    assert.equal(host.stopEffects(), 1);
    const receipt = host.receipt();
    assert.ok(receipt);
    assert.deepEqual(await control.dispatch({ name: "root.queryChildren", operationId }), receipt);
    assert.equal(host.stopEffects(), 1);
    assert.deepEqual(host.requests.map(request => request.name),
        ["root.beginDrain", "root.stopChildren", "root.queryChildren"]);
});

for (const mode of ["child-swap", "child-state", "child-error", "child-partition", "child-extra"]) {
    test(`AP12.04 root child receipt rejects ${mode} without retry`, async t => {
        const runtime = await workspace(t);
        const host = await authority(t, runtime.claimId, mode);
        const control = bindRootControl(host.attach, binding, runtime.claimId);
        t.after(() => control.dispose());
        const operationId = randomUUID();
        assert.deepEqual(await control.dispatch({ name: "root.beginDrain", operationId }), host.intent());
        await assert.rejects(control.dispatch({ name: "root.stopChildren", operationId }), { code: "InvalidContract" });
        assert.equal(host.stopEffects(), 1);
        assert.deepEqual(host.requests.map(request => request.name), ["root.beginDrain", "root.stopChildren"]);
    });
}

test("AP12.04 a root command landing while the single-instance pipe re-arms is retried", { timeout: 10_000 }, async t => {
    const runtime = await workspace(t);
    const host = await authority(t, runtime.claimId, "rearm");
    assert.deepEqual(await runtime.exchange(host.attach), { result: null });
    const operationId = randomUUID();
    assert.deepEqual(await runtime.exchange({ name: "root.beginDrain", operationId }), { result: host.intent() });
    await host.gap;
    assert.deepEqual(await runtime.exchange({ name: "root.stopChildren", operationId }), { result: host.receipt() });
    assert.deepEqual(host.requests.map(request => request.name), ["root.beginDrain", "root.stopChildren"]);
    assert.equal(host.stopEffects(), 1);
});

function frozenChildren() {
    const writer = randomUUID();
    const first = randomUUID();
    const second = randomUUID();
    const targets = [
        { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration, terminalId: randomUUID(), terminalGeneration: 1, processClaimId: first },
        { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration, terminalId: randomUUID(), terminalGeneration: 1, processClaimId: second },
    ].sort((left, right) => left.terminalId < right.terminalId ? -1 : 1);
    const intent: RootDrainIntent = { schemaVersion: 1, owner: structuredClone(binding), operationId: randomUUID(),
        workspaceClaimId: writer, state: "draining", processClaimIds: [writer, first, second].sort(), terminalTargets: targets, resourceClaimIds: [] };
    const receipt: RootChildStop = { schemaVersion: 1, state: "children-stopped",
        stoppedProcessClaimIds: [first, second].sort(), unresolvedProcessClaimIds: [],
        stoppedTerminalTargets: structuredClone(targets), unresolvedTerminalTargets: [], processRecordError: null };
    return { intent, receipt, writer, first, second, targets };
}

test("AP12.04 child stop receipt validates the frozen partition and isolates mutation", () => {
    const { intent, receipt, writer, first, second, targets } = frozenChildren();
    assert.deepEqual(checkedRootDrainIntent(intent, binding, writer, intent.operationId), intent);
    const checked = checkedRootChildStop(receipt, writer, intent);
    assert.deepEqual(checked, receipt);
    assert.notEqual(checked, receipt);
    checked.stoppedProcessClaimIds.length = 0;
    checked.stoppedTerminalTargets[0].terminalId = randomUUID();
    assert.equal(receipt.stoppedProcessClaimIds.length, 2);
    assert.equal(receipt.stoppedTerminalTargets[0].terminalId, targets[0].terminalId);
    const partial: RootChildStop = { ...receipt, state: "children-unresolved", stoppedProcessClaimIds: [first], unresolvedProcessClaimIds: [second],
        stoppedTerminalTargets: targets.filter(target => target.processClaimId === first),
        unresolvedTerminalTargets: targets.filter(target => target.processClaimId === second) };
    assert.deepEqual(checkedRootChildStop(partial, writer, intent), partial);
    const errored: RootChildStop = { ...receipt, state: "children-unresolved", processRecordError: "StorageWriteFailed" };
    assert.deepEqual(checkedRootChildStop(errored, writer, intent), errored);
});

test("AP12.04 child stop receipt rejects writer claims, ordering, foreign targets and state drift", () => {
    const { intent, receipt, writer, second, targets } = frozenChildren();
    const reject = (value: unknown) => assert.throws(() => checkedRootChildStop(value, writer, intent), { code: "InvalidContract" });
    reject({ ...receipt, stoppedProcessClaimIds: [randomUUID()], unresolvedProcessClaimIds: [] });
    reject({ ...receipt, stoppedProcessClaimIds: [writer, second].sort(), unresolvedProcessClaimIds: [] });
    reject({ ...receipt, stoppedProcessClaimIds: [...receipt.stoppedProcessClaimIds].reverse() });
    reject({ ...receipt, stoppedProcessClaimIds: [], unresolvedProcessClaimIds: [] });
    reject({ ...receipt, stoppedTerminalTargets: [...receipt.stoppedTerminalTargets].reverse() });
    reject({ ...receipt, stoppedTerminalTargets: [receipt.stoppedTerminalTargets[0], { ...receipt.stoppedTerminalTargets[1], terminalGeneration: 2 }] });
    reject({ ...receipt, stoppedTerminalTargets: [{ ...targets[0], rootId: randomUUID(), restoreGeneration: randomUUID() }, targets[1]] });
    reject({ ...receipt, state: "children-unresolved" });
    reject({ ...receipt, state: "children-stopped", processRecordError: "StorageWriteFailed" });
    reject({ ...receipt, schemaVersion: 2 });
    reject({ ...receipt, retry: 1 });
    reject(null);
});

test("AP12.04 frozen intent admits a valid child receipt and rejects a tampered nested one", () => {
    const { intent, receipt, writer } = frozenChildren();
    const stored = checkedRootDrainIntent({ ...intent, childStop: structuredClone(receipt) }, binding, writer, intent.operationId);
    assert.deepEqual(stored.childStop, receipt);
    assert.notEqual(stored.childStop, receipt);
    stored.childStop!.stoppedProcessClaimIds.length = 0;
    assert.equal(receipt.stoppedProcessClaimIds.length, 2);
    assert.throws(() => checkedRootDrainIntent({ ...intent, childStop: { ...receipt, state: "children-unresolved" } }, binding, writer, intent.operationId), { code: "InvalidContract" });
    assert.throws(() => checkedRootDrainIntent({ ...intent, childStop: { ...receipt, schemaVersion: 2 } }, binding, writer, intent.operationId), { code: "InvalidContract" });
    assert.throws(() => checkedRootDrainIntent({ ...intent, childStop: { ...receipt, retry: 1 } }, binding, writer, intent.operationId), { code: "InvalidContract" });
    const plain = checkedRootDrainIntent(intent, binding, writer, intent.operationId);
    assert.deepEqual(plain, intent);
    assert.equal(Object.hasOwn(plain, "childStop"), false);
});

test("AP12.04 root writer stop requires a complete child receipt and replays byte-identically", { timeout: 10_000 }, async t => {
    const runtime = await workspace(t);
    const host = await authority(t, runtime.claimId);
    const control = bindRootControl(host.attach, binding, runtime.claimId);
    t.after(() => control.dispose());
    const operationId = randomUUID();
    await control.dispatch({ name: "root.beginDrain", operationId });
    await assert.rejects(control.dispatch({ name: "root.stopWriter", operationId }), { code: "OperationConflict" });
    await assert.rejects(control.dispatch({ name: "root.queryWriter", operationId }), { code: "OperationConflict" });
    assert.equal(host.writerStopEffects(), 0);
    await control.dispatch({ name: "root.stopChildren", operationId });
    assert.equal(host.writerStopEffects(), 0);
    const first = await control.dispatch({ name: "root.stopWriter", operationId }) as RootWriterStop;
    assert.deepEqual(first, host.writerReceipt());
    assert.equal(host.writerStopEffects(), 1);
    first.parentExited = false;
    const replay = await control.dispatch({ name: "root.stopWriter", operationId });
    const query = await control.dispatch({ name: "root.queryWriter", operationId });
    assert.deepEqual(replay, host.writerReceipt());
    assert.deepEqual(query, host.writerReceipt());
    assert.notEqual(replay, query);
    assert.equal(JSON.stringify(replay), JSON.stringify(query));
    assert.equal(host.writerStopEffects(), 1);
    const drain = await control.dispatch({ name: "root.queryDrain", operationId }) as RootDrainIntent;
    assert.deepEqual(drain.writerStop, host.writerReceipt());
    assert.deepEqual(host.requests.map(request => request.name),
        ["root.beginDrain", "root.stopWriter", "root.queryWriter", "root.stopChildren", "root.stopWriter", "root.stopWriter", "root.queryWriter", "root.queryDrain"]);
});

test("AP12.04 live writer readiness is acknowledged before the surviving Host stop", { timeout: 10_000 }, async t => {
    const runtime = await workspace(t);
    const host = await authority(t, runtime.claimId);
    const control = bindRootControl(host.attach, binding, runtime.claimId);
    t.after(() => control.dispose());
    const operationId = randomUUID();
    await control.dispatch({ name: "root.beginDrain", operationId });
    await assert.rejects(control.dispatch({ name: "root.readyWriter", operationId }), { code: "OperationConflict" });
    assert.equal(host.writerStopEffects(), 0);
    await control.dispatch({ name: "root.stopChildren", operationId });
    const ready = await control.dispatch({ name: "root.readyWriter", operationId }) as RootWriterReady;
    assert.deepEqual(ready, { schemaVersion: 1, state: "writer-ready", writerClaimId: runtime.claimId });
    assert.equal(host.writerStopEffects(), 0);
    await assert.rejects(control.dispatch({ name: "root.queryWriter", operationId }), { code: "OperationConflict" });
    assert.deepEqual(host.requests.map(request => request.name),
        ["root.beginDrain", "root.stopChildren", "root.readyWriter", "root.queryWriter"]);
});

test("AP12.04 lost root writer stop reply recovers by query only", { timeout: 10_000 }, async t => {
    const runtime = await workspace(t);
    const host = await authority(t, runtime.claimId, "drop-writer-stop");
    const control = bindRootControl(host.attach, binding, runtime.claimId);
    t.after(() => control.dispose());
    const operationId = randomUUID();
    await control.dispatch({ name: "root.beginDrain", operationId });
    await control.dispatch({ name: "root.stopChildren", operationId });
    await assert.rejects(control.dispatch({ name: "root.stopWriter", operationId }), { code: "HostAuthorityUnavailable" });
    assert.equal(host.writerStopEffects(), 1);
    const receipt = host.writerReceipt();
    assert.ok(receipt);
    assert.deepEqual(await control.dispatch({ name: "root.queryWriter", operationId }), receipt);
    assert.equal(host.writerStopEffects(), 1);
    assert.deepEqual(host.requests.map(request => request.name),
        ["root.beginDrain", "root.stopChildren", "root.stopWriter", "root.queryWriter"]);
});

for (const mode of ["writer-swap", "writer-state", "writer-evidence", "writer-error", "writer-extra"]) {
    test(`AP12.04 root writer receipt rejects ${mode} without retry`, async t => {
        const runtime = await workspace(t);
        const host = await authority(t, runtime.claimId, mode);
        const control = bindRootControl(host.attach, binding, runtime.claimId);
        t.after(() => control.dispose());
        const operationId = randomUUID();
        await control.dispatch({ name: "root.beginDrain", operationId });
        await control.dispatch({ name: "root.stopChildren", operationId });
        await assert.rejects(control.dispatch({ name: "root.stopWriter", operationId }), { code: "InvalidContract" });
        assert.equal(host.writerStopEffects(), 1);
        assert.deepEqual(host.requests.map(request => request.name), ["root.beginDrain", "root.stopChildren", "root.stopWriter"]);
    });
}

test("AP12.04 frozen intent admits a valid writer stop and rejects a tampered nested one", () => {
    const { intent, receipt, writer } = frozenChildren();
    const storedIntent = checkedRootDrainIntent({ ...intent, childStop: structuredClone(receipt) }, binding, writer, intent.operationId);
    const writerStop: RootWriterStop = { schemaVersion: 1, state: "writer-stopped", writerClaimId: writer,
        parentExited: true, exitCode: 0, jobEmpty: true, fenceError: null, processRecordError: null };
    const checked = checkedRootWriterStop(writerStop, writer, storedIntent);
    assert.deepEqual(checked, writerStop);
    assert.notEqual(checked, writerStop);
    const nested = checkedRootDrainIntent({ ...storedIntent, writerStop: structuredClone(writerStop) }, binding, writer, intent.operationId);
    assert.deepEqual(nested.writerStop, writerStop);
    nested.writerStop!.parentExited = false;
    assert.equal(writerStop.parentExited, true);
    const unresolved: RootWriterStop = { ...writerStop, state: "writer-unresolved", parentExited: false, exitCode: null, jobEmpty: false };
    assert.deepEqual(checkedRootWriterStop(unresolved, writer, storedIntent), unresolved);
    const rejectWriter = (value: unknown) => assert.throws(() => checkedRootWriterStop(value, writer, storedIntent), { code: "InvalidContract" });
    rejectWriter({ ...writerStop, writerClaimId: randomUUID() });
    rejectWriter({ ...writerStop, state: "writer-unresolved" });
    rejectWriter({ ...writerStop, parentExited: false });
    rejectWriter({ ...writerStop, exitCode: null });
    rejectWriter({ ...writerStop, jobEmpty: false });
    rejectWriter({ ...writerStop, processRecordError: "StorageWriteFailed" });
    rejectWriter({ ...writerStop, fenceError: "StorageWriteFailed" });
    rejectWriter({ ...writerStop, fenceError: "NotARegisteredCode" });
    rejectWriter({ ...writerStop, schemaVersion: 2 });
    rejectWriter({ ...writerStop, retry: 1 });
    rejectWriter(null);
    const writerReady: RootWriterReady = { schemaVersion: 1, state: "writer-ready", writerClaimId: writer };
    assert.deepEqual(checkedRootWriterReady(writerReady, writer), writerReady);
    assert.throws(() => checkedRootWriterReady({ ...writerReady, writerClaimId: randomUUID() }, writer), { code: "InvalidContract" });
    assert.throws(() => checkedRootWriterReady({ ...writerReady, state: "writer-stopped" }, writer), { code: "InvalidContract" });
    assert.throws(() => checkedRootWriterReady({ ...writerReady, extra: true }, writer), { code: "InvalidContract" });
    const plain = checkedRootDrainIntent(intent, binding, writer, intent.operationId);
    assert.throws(() => checkedRootWriterStop(writerStop, writer, plain), { code: "InvalidContract" });
    assert.throws(() => checkedRootDrainIntent({ ...intent, writerStop }, binding, writer, intent.operationId), { code: "InvalidContract" });
    assert.throws(() => checkedRootDrainIntent({ ...storedIntent, writerStop: { ...writerStop, writerClaimId: randomUUID() } }, binding, writer, intent.operationId), { code: "InvalidContract" });
    assert.throws(() => checkedRootDrainIntent({ ...storedIntent, writerStop: { ...writerStop, extra: true } }, binding, writer, intent.operationId), { code: "InvalidContract" });
    const partialChild: RootChildStop = { ...receipt, state: "children-unresolved",
        stoppedProcessClaimIds: [receipt.stoppedProcessClaimIds[0]], unresolvedProcessClaimIds: [receipt.stoppedProcessClaimIds[1]],
        stoppedTerminalTargets: [receipt.stoppedTerminalTargets[0]], unresolvedTerminalTargets: [receipt.stoppedTerminalTargets[1]] };
    assert.throws(() => checkedRootDrainIntent({ ...intent, childStop: partialChild, writerStop }, binding, writer, intent.operationId), { code: "InvalidContract" });
});
