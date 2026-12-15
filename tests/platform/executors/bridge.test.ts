import { splitFirmwareOutput } from "../../../packages/linux-executor/src/firmware.ts";
import assert from "node:assert/strict";
import { spawn, type ChildProcess } from "node:child_process";
import { createHash, createHmac, generateKeyPairSync, randomBytes, randomUUID, sign } from "node:crypto";
import { createServer } from "node:net";
import { DatabaseSync } from "node:sqlite";
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test, type TestContext } from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";
import { ContractError, MAX_FRAME_BYTES, validateContract } from "../../../packages/contracts/src/index.ts";
import { canonicalDigest, canonicalize } from "../../../packages/contracts/src/index.ts";
import { launchPayload } from "../../../packages/workspace-service/src/executors/admission.ts";
import type { ExecutorRunBinding } from "../../../packages/contracts/src/index.ts";
import {
    buildHelperDistribution,
    handleRequestLine,
    HelperError,
    installHelperDistribution,
    type ExecutorCapabilityRegistry,
    type InspectFacts,
    type ProcessRunner,
    type SpawnOutcome,
    type SystemFactsProvider,
} from "../../../packages/linux-executor/src/index.ts";
import {
    buildSshArgs,
    buildSshPreflightArgs,
    ExecutorClient,
    ExecutorClientError,
    LocalExecutorTransport,
    SshExecutorTransport,
    verifySshInstallPins,
    type ExecutorTransport,
    type SshExecutorOptions,
} from "../../../packages/workspace-service/src/executors/client.ts";
import {
    assembleLinuxProfile,
    inspectLinuxProfile,
    loadSealedLinuxProfile,
    sealLinuxProfile,
    validateExecutorRunBinding,
} from "../../../packages/workspace-service/src/executors/profiles.ts";
import {
    ExecutorControlHost,
    handleExecutorControl,
    type ExecutorConnectionSpec,
} from "../../../packages/workspace-service/src/executors/control.ts";
import { dispatchHostRun, dispatchLinuxRun, hostRunIntent } from "../../../packages/workspace-service/src/executors/dispatch.ts";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";
import { bindRootControl } from "../../../packages/workspace-service/src/lifecycle/root-drain.ts";
import { E19DispatchPool, type DispatchDecision } from "../../../packages/workspace-service/src/executors/pool.ts";
import { completionPayload, createCompletionAuthority, type VerifiedCompletionRun, type CompletionProof } from "../../../packages/workspace-service/src/executors/completion.ts";
import { ContentStore } from "../../../packages/workspace-service/src/content/store.ts";

const ref = {
    id: "11111111-1111-4111-8111-111111111111",
    version: "1",
    digest: "a".repeat(64),
};
const testHostKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAINdamAGCsQq31Uv+08lkBzoO4XLz2qYjJa8CGmj3B1Ea";
const testHostKeyDigest = "SHA256:bbXpuKG6zhzdmnxq256TlqzFBzRl2f6OOg722cYNbU8";
const testHostKeyAlias = "chipdeck-6db5e9b8a1bace1cdd9a7c6adb9e9396acc5073465d9fe8e3a0ef6d9c60d6d4f";

const facts: InspectFacts = {
    agentProtocolVersion: "1",
    identity: { hostId: "machine-1", bootId: "boot-1", distributionId: "ubuntu", userId: "dev" },
    filesystem: {
        identity: "statfs:4208:4096",
        caseSensitive: true,
        symlinks: true,
        unixModes: true,
        freeBytes: 1073741824,
    },
    capabilities: ["inspect", "prepare", "run", "status", "cancel", "readArtifact"],
};

const authority = {
    rootId: "root-1",
    restoreGeneration: "gen-1",
    authorityId: "authority-1",
    authorityEpoch: "epoch-1",
    fencingToken: "token-1",
};

const binding: ExecutorRunBinding = {
    executorProfileRef: ref,
    parentOperationId: "op-1",
    remoteRunId: "run-1",
    executorBootId: "boot-1",
    processClaimId: "claim-1",
    authorityBinding: authority,
    inputManifestRef: ref,
};

test("E19 authenticated Workspace dispatch validates the owner and terminal result without replay", async t => {
    const owner = {
        rootId: randomUUID(), restoreGeneration: randomUUID(), ownerId: randomUUID(), ownerEpoch: randomUUID(),
        userSid: "S-1-5-21-1-1-1-1001", hostAuthorityId: randomUUID(), authorityEpoch: randomUUID(), rootClaimId: randomUUID(),
    };
    const endpoint = "ChipDeck-Executor-Test-" + randomUUID();
    const key = randomBytes(32);
    const workspaceClaimId = randomUUID();
    const request = () => ({ binding: { ...binding, remoteRunId: randomUUID(), parentOperationId: randomUUID(),
        authorityBinding: { ...authority, rootId: owner.rootId, restoreGeneration: owner.restoreGeneration,
            authorityId: owner.hostAuthorityId, authorityEpoch: owner.authorityEpoch } },
        executable: "/usr/bin/true", args: ["--test"], timeoutMs: 1_000 });
    const success = { status: "succeeded", exitCode: 0, timedOut: false };
    const seen: Record<string, unknown>[] = [];
    let reply: unknown = success;
    let mode = "ok";
    let token = authority.fencingToken;
    const server = createServer(socket => {
        let challenge: Buffer | undefined;
        let bytes: Buffer = Buffer.alloc(0);
        const send = (body: Buffer) => {
            const header = Buffer.alloc(4);
            header.writeUInt32LE(body.length);
            socket.write(Buffer.concat([header, body]));
        };
        socket.on("data", chunk => {
            bytes = Buffer.concat([bytes, chunk]);
            if (bytes.length < 4 || bytes.length < bytes.readUInt32LE() + 4) return;
            const frame = bytes.subarray(4);
            bytes = Buffer.alloc(0);
            if (!challenge) {
                challenge = frame;
                send(createHmac("sha256", mode === "untrusted" ? randomBytes(32) : key).update(frame).digest());
                return;
            }
            const command = JSON.parse(frame.toString("utf8"));
            assert.equal(command.nonce, challenge.toString("hex"));
            seen.push(command);
            if (mode === "lost") { socket.end(); return; }
            if (mode === "revoke") token = "other";
            send(Buffer.from(JSON.stringify({ protocolVersion: 1, nonce: command.nonce,
                operationId: mode === "foreign" ? randomUUID() : command.operationId,
                result: mode === "denied" ? null : reply, error: mode === "denied" ? "OperationConflict" : null })));
        });
    });
    await new Promise<void>((resolve, reject) => {
        server.once("error", reject);
        server.listen("\\\\.\\pipe\\" + endpoint, resolve);
    });
    t.after(() => server.close());
    const control = bindRootControl({ name: "root.attach", endpoint, launchKey: key.toString("hex"), workspaceClaimId },
        owner, workspaceClaimId);
    t.after(() => control.dispose());
    const dispatch = (input = request()) => control.dispatchExecutor!(input);
    const bad = request();
    bad.binding.authorityBinding.rootId = randomUUID();
    await assert.rejects(dispatch(bad), { code: "OwnerIdentityMismatch" });
    mode = "untrusted";
    await assert.rejects(dispatch(), { code: "OwnerIdentityMismatch" });
    assert.equal(seen.length, 0);
    mode = "ok";
    const input = request();
    const frozen = structuredClone(input);
    const pending = dispatch(input);
    input.args[0] = "--modified";
    assert.deepEqual(await pending, success);
    assert.deepEqual(seen[0], { protocolVersion: 1, name: "executor.dispatch", nonce: seen[0]?.nonce,
        authorityId: owner.hostAuthorityId, authorityEpoch: owner.authorityEpoch, owner, workspaceClaimId,
        operationId: frozen.binding.parentOperationId, request: frozen });
    for (const accepted of [{ status: "running", timedOut: true, exitCode: null },
        { status: "failed", timedOut: false, exitCode: null }, { status: "cancelled", timedOut: false, exitCode: 0 }]) {
        reply = accepted;
        const run = request();
        assert.deepEqual(await dispatch(run), accepted);
        await assert.rejects(dispatch(run), { code: "OperationConflict" });
    }
    for (const invalid of [{ ...success, exitCode: 1 }, { ...success, timedOut: true }, { ...success, status: "unknown" },
        { ...success, status: "running" }, { ...success, artifacts: [] }]) {
        reply = invalid;
        await assert.rejects(dispatch(), { code: "InvalidContract" });
    }
    reply = success;
    for (const [scenario, code] of [["foreign", "OwnerIdentityMismatch"], ["lost", "HostAuthorityUnavailable"],
        ["denied", "OperationConflict"]] as const) {
        mode = scenario;
        const run = request();
        const before: number = seen.length;
        await assert.rejects(dispatch(run), { code });
        token = authority.fencingToken;
        await assert.rejects(dispatch(run), { code: "OperationConflict" });
        assert.equal(seen.length, before + 1);
    }

    const directory = mkdtempSync(join(tmpdir(), "e19-journal-"));
    const path = join(directory, "workspace.sqlite");
    const root = { rootId: owner.rootId, restoreGeneration: owner.restoreGeneration };
    const context = { binding: root, scopeId: "executor-test", actor: "operator" };
    let store = WorkspaceStore.create(path, root);
    t.after(() => { store.close(); rmSync(directory, { recursive: true, force: true }); });
    store.transaction(state => state.policies.push({
        scopeId: context.scopeId, epoch: 1, grantVersion: 1, principals: [context.actor],
        allowedCapabilities: ["executor.dispatch"], allowedResourceKeys: ["executor:claim-1", "executor:claim-2", "executor:claim-3"],
        revokedSources: [], revokedCapabilities: [], canRead: true, canDispatch: true,
    }));
    const completed = request();
    const { store: content, profile, sealed } = sealedProfileStore(t);
    const keys = generateKeyPairSync("ed25519");
    const node = { facts, effectiveUid: 1000, hostKeyDigest: testHostKeyDigest, capacity: 1,
        helperDigest: profile.agentBinaryDigest, bundleDigest: "d".repeat(64), startupDigest: "e".repeat(64), executableDigest: "f".repeat(64) };
    let observation = node;
    const validity = { issuedAt: Date.now() - 1, expiresAt: Date.now() + 60_000 };
    let signature = "";
    let verified: VerifiedCompletionRun[] = [];
    let reads = 0;
    const completionAuthority = createCompletionAuthority({ publicKey: keys.publicKey,
        readVerifiedRuns: async () => { reads++; validity.expiresAt = Date.now() - 1; return verified; },
        sign: async payload => sign(null, payload, keys.privateKey) });
    const verifiedRelease = Symbol("independently verified terminal receipt");
    const pool = new E19DispatchPool([{ id: profile.id, capabilities: ["ngspice"], maxTasks: 1,
        activeTasks: 0, productAdmitted: true, available: true }], { productDispatchEnabled: true,
        completionAuthority, verifyCompletion: (frozen, proof) => proof === verifiedRelease && frozen.runId === run.binding.remoteRunId,
        nodeAuthority: { publicKey: keys.publicKey, observe: () => observation, approvalFor: () => ({ ...validity, signature }) } });
    const plan = { taskId: "sim-1", tenantId: "test", projectId: "test-project", toolchainSha256: "b".repeat(64) };
    pool.enqueue({ id: plan.taskId, tenantId: plan.tenantId, capability: "ngspice", inputSha256: ref.digest });
    const decision = pool.dispatchNext()!;
    const run: import("../../../packages/contracts/src/index.ts").ExecutorDispatchRequest = request();
    run.binding.executorProfileRef = sealed;
    run.binding.remoteRunId = decision.runId;
    const admit = () => pool.submitHostTask(plan.tenantId, plan.taskId, content, control, run, plan, {
        store, context, authorizationBinding: { kind: "scope-grant", scopeId: context.scopeId, grantVersion: 1, approvedEpoch: 1 },
        policy: { checkCurrent: () => hostRunIntent(run) }, currentFencingToken: () => token });
    const bindingDigest = createHash("sha256").update(canonicalize({ decision, binding: run.binding,
        spec: { executable: run.executable, args: run.args }, plan })).digest("hex");
    const beforeAdmission = seen.length;
    mode = "ok";
    await assert.rejects(admit(), { code: "OperationConflict" });
    signature = sign(null, launchPayload(decision, run, node, bindingDigest, validity), keys.privateKey).toString("base64");
    for (const change of [{ capacity: 0 }, { effectiveUid: 0 }, { hostKeyDigest: "different" }, { startupDigest: "1".repeat(64) },
        { facts: { ...facts, identity: { ...facts.identity, bootId: "new-boot" } } }]) {
        observation = { ...node, ...change };
        await assert.rejects(admit());
    }
    observation = node;
    run.args.push("--changed");
    await assert.rejects(admit(), { code: "OperationConflict" });
    run.args.pop();
    assert.equal(seen.length, beforeAdmission);
    verified = [{ decision, binding: run.binding, spec: { executable: run.executable, args: run.args }, plan,
        bindingSha256: bindingDigest, expiresAt: Date.now() + 30_000,
        artifact: { bindingSha256: bindingDigest, path: "ngspice.log", sha256: "a".repeat(64) },
        termination: { bindingSha256: bindingDigest, status: "succeeded", exitCode: 0, processTreeTerminated: true } }];
    assert.equal((await admit()).state, "succeeded");
    observation = { ...node, capacity: 0 };
    assert.equal((await admit()).state, "succeeded");
    assert.equal(reads, 1);
    assert.equal(seen.length, beforeAdmission + 1);
    assert.equal(pool.assignment(plan.tenantId, plan.taskId)?.runId, decision.runId);
    assert.equal(pool.complete(plan.tenantId, plan.taskId, success), false);
    assert.equal(pool.complete(plan.tenantId, plan.taskId, verifiedRelease), true);
    assert.equal(pool.assignment(plan.tenantId, plan.taskId), undefined);
    assert.equal((await admit()).state, "succeeded");
    run.args.push("--changed-after-release");
    await assert.rejects(admit(), { code: "OperationConflict" });
    run.args.pop();
    assert.equal(reads, 1);
    assert.equal(seen.length, beforeAdmission + 1);
    const lost = request();
    const revoked = request();
    revoked.binding.processClaimId = "claim-2";
    let current = hostRunIntent(completed);
    let bound = control;
    const submit = (run: typeof completed) => dispatchHostRun(bound, run, {
        store, context, authorizationBinding: { kind: "scope-grant", scopeId: context.scopeId, grantVersion: 1, approvedEpoch: 1 },
        policy: { checkCurrent: () => current }, currentFencingToken: () => token,
    });
    const initial: number = seen.length;
    mode = "ok";
    assert.equal((await submit(request())).state, "failed", "an unapproved request reached the Host");
    const inFlight = submit(completed);
    assert.equal((await submit(completed)).state, "running");
    const receipt = await inFlight;
    assert.equal(receipt.state, "succeeded");
    assert.deepEqual(store.read().holds, []);
    mode = "lost";
    current = hostRunIntent(lost);
    const interrupted = await submit(lost);
    assert.equal(interrupted.state, "interrupted");
    assert.equal(seen.length, initial + 2);
    store.close();
    control.dispose();
    store = WorkspaceStore.open(path, root);
    bound = bindRootControl({ name: "root.attach", endpoint, launchKey: key.toString("hex"), workspaceClaimId },
        owner, workspaceClaimId);
    t.after(() => bound.dispose());
    mode = "ok";
    assert.equal((await admit()).state, "succeeded");
    assert.equal(reads, 1);
    assert.deepEqual(await submit(completed), receipt);
    assert.deepEqual(await submit(lost), interrupted);
    await assert.rejects(submit({ ...lost, args: ["--changed"] }), { code: "OperationConflict" });
    const renamed = request();
    renamed.binding.remoteRunId = lost.binding.remoteRunId;
    current = hostRunIntent(renamed);
    await assert.rejects(submit(renamed), { code: "OperationConflict" });
    assert.equal(seen.length, initial + 2, "reopening replayed a completed or interrupted run");
    assert.deepEqual(store.read().holds, [{ operationId: lost.binding.parentOperationId, resourceKey: "executor:claim-1" }]);
    assert.equal(JSON.stringify(store.read().operations).includes("--test"), false);
    mode = "revoke";
    current = hostRunIntent(revoked);
    assert.equal((await submit(revoked)).state, "interrupted");
    assert.equal(store.read().holds.length, 2);
    mode = "ok";
    token = authority.fencingToken;
    reply = { status: "running", timedOut: true, exitCode: null };
    const timedOut = request();
    timedOut.binding.processClaimId = "claim-3";
    current = hostRunIntent(timedOut);
    assert.equal((await submit(timedOut)).state, "interrupted");
    assert.equal((await submit(timedOut)).state, "interrupted");
    assert.equal(seen.length, initial + 4);
    assert.equal(store.read().holds.length, 3);
    // A separate reservation with a successful Host reply but no process-tree proof stays held.
    const unverified = new E19DispatchPool([{ id: profile.id, capabilities: ["ngspice"], maxTasks: 1,
        activeTasks: 0, productAdmitted: true, available: true }], { productDispatchEnabled: true, completionAuthority,
        nodeAuthority: { publicKey: keys.publicKey, observe: () => node, approvalFor: () => ({ ...validity, signature }) } });
    verified = [];
    reply = success;
    validity.expiresAt = Date.now() + 60_000;
    unverified.enqueue({ id: plan.taskId, tenantId: plan.tenantId, capability: "ngspice", inputSha256: ref.digest });
    const next = unverified.dispatchNext()!;
    run.binding = { ...run.binding, remoteRunId: next.runId, parentOperationId: randomUUID(), processClaimId: "claim-4" };
    store.transaction(state => state.policies[0]!.allowedResourceKeys.push("executor:claim-4"));
    const pendingDigest = () => createHash("sha256").update(canonicalize({ decision: next, binding: run.binding,
        spec: { executable: run.executable, args: run.args }, plan })).digest("hex");
    const pendingSubmit = () => unverified.submitHostTask(plan.tenantId, plan.taskId, content, bound, run, plan, {
        store, context, authorizationBinding: { kind: "scope-grant", scopeId: context.scopeId, grantVersion: 1, approvedEpoch: 1 },
        policy: { checkCurrent: () => hostRunIntent(run) }, currentFencingToken: () => token });
    run.binding.executorProfileRef = { ...sealed, version: "999" };
    signature = sign(null, launchPayload(next, run, node, pendingDigest(), validity), keys.privateKey).toString("base64");
    await assert.rejects(pendingSubmit(), { code: "OperationConflict" });
    run.binding.executorProfileRef = sealed;
    signature = sign(null, launchPayload(next, run, node, pendingDigest(), validity), keys.privateKey).toString("base64");
    assert.equal((await pendingSubmit()).state, "interrupted");
    assert.equal((await pendingSubmit()).state, "interrupted");
    assert.equal(seen.length, initial + 5);
    assert.equal(store.read().holds.length, 4);
});

class InstantRunner implements ProcessRunner {
    private nextPid = 5000;
    private readonly alive = new Set<number>();

    spawn(spec: { stdoutPath: string }) {
        writeFileSync(spec.stdoutPath, "instant-output\n", "utf8");
        const pid = this.nextPid++;
        this.alive.add(pid);
        const exited = Promise.resolve<SpawnOutcome>({ exitCode: 0, signal: null });
        void exited.then(() => { this.alive.delete(pid); });
        return { pid, pgid: pid, exited };
    }

    groupAlive(pgid: number): boolean {
        return this.alive.has(pgid);
    }

    terminateGroup(): void {}
}

const fakeFacts: SystemFactsProvider = {
    machineId: () => "machine-1",
    bootId: () => "boot-1",
    userId: () => "dev",
    distributionId: () => "ubuntu",
    statfs: () => ({ type: 4208, bsize: 4096, bfree: 262144 }),
    probeCaseSensitive: () => true,
    symlinksSupported: () => true,
    unixModesSupported: () => true,
};

class HangingRunner implements ProcessRunner {
    private readonly alive = new Set<number>();
    private readonly resolvers = new Map<number, (outcome: SpawnOutcome) => void>();
    private nextPid = 7000;

    spawn(spec: { stdoutPath: string }) {
        writeFileSync(spec.stdoutPath, "", "utf8");
        const pid = this.nextPid++;
        this.alive.add(pid);
        let resolveExit!: (outcome: SpawnOutcome) => void;
        const exited = new Promise<SpawnOutcome>((resolve) => { resolveExit = resolve; });
        this.resolvers.set(pid, resolveExit);
        return { pid, pgid: pid, exited };
    }

    groupAlive(pgid: number): boolean {
        return this.alive.has(pgid);
    }

    terminateGroup(pgid: number, signal: string): void {
        if (this.alive.delete(pgid)) this.resolvers.get(pgid)?.({ exitCode: null, signal });
    }
}

const inProcessRegistry: ExecutorCapabilityRegistry = {
    resolve(executable: string) {
        if (executable === "/bin/echo" || executable === "/usr/bin/sleep") {
            return { toolId: executable.replaceAll("/", "-").slice(1), path: executable, sha256: "0".repeat(64) };
        }
        throw new HelperError("ExecutorUnsupported", `executable is not registered: ${executable}`);
    },
    verify() {},
};

function inProcessTransport(remoteRoot: string, runner: ProcessRunner = new InstantRunner()): ExecutorTransport {
    const deps = { facts: fakeFacts, runner, registry: inProcessRegistry };
    return {
        request: (line: string) => handleRequestLine(line, deps),
        close: async () => {},
        remoteRoot,
    } as ExecutorTransport;
}

function countingTransport(inner: ExecutorTransport): ExecutorTransport & { calls: number } {
    const wrapper = {
        calls: 0,
        request: async (line: string) => {
            wrapper.calls++;
            return inner.request(line);
        },
        close: () => inner.close(),
    };
    return wrapper;
}

function sealedProfileStore(t: TestContext, bindRemoteRoot = false, omitDistributionId = false) {
    const root = makeRoot(t);
    const store = ContentStore.create(join(root, "content"));
    t.after(() => store.close());
    const profileFacts = omitDistributionId
        ? { ...facts, identity: { ...facts.identity, distributionId: undefined } }
        : facts;
    const profile = assembleLinuxProfile({
        id: "profile-1",
        revision: 1,
        kind: "linux-connector",
        facts: profileFacts,
        agentBinaryDigest: "b".repeat(64),
        remoteRoot: bindRemoteRoot ? root : "/srv/chipdeck/runs",
        environmentRef: ref,
        networkPolicyRef: ref,
        supportedFamilies: ["yocto"],
        sshHostKeyDigest: testHostKeyDigest,
        sshHostPublicKey: testHostKey,
    });
    const sealed = sealLinuxProfile(store, profile, "66666666-6666-4666-8666-666666666666");
    return { root, store, profile, sealed };
}

function dispatchBinding(sealedRef: typeof ref): ExecutorRunBinding {
    return {
        executorProfileRef: sealedRef,
        parentOperationId: "op-dispatch-1",
        remoteRunId: "run-dispatch-1",
        executorBootId: "boot-1",
        processClaimId: "claim-1",
        authorityBinding: { ...authority },
        inputManifestRef: ref,
    };
}

function makeRoot(t: TestContext): string {
    const root = mkdtempSync(join(tmpdir(), "chipdeck-bridge-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    return root;
}

async function flush(): Promise<void> {
    await new Promise((resolve) => setImmediate(resolve));
    await new Promise((resolve) => setImmediate(resolve));
}

test("profile assembly maps inspect facts and validates against the frozen schema", () => {
    const profile = assembleLinuxProfile({
        id: "profile-1",
        revision: 1,
        kind: "linux-connector",
        facts,
        agentBinaryDigest: "b".repeat(64),
        credentialRef: "cred-1",
        remoteRoot: "/srv/chipdeck/runs",
        environmentRef: ref,
        networkPolicyRef: ref,
        supportedFamilies: ["yocto", "buildroot"],
        sshHostKeyDigest: testHostKeyDigest,
        sshHostPublicKey: testHostKey,
    });
    assert.equal(profile.identity.hostId, "machine-1");
    assert.equal(profile.identity.distributionId, "ubuntu");
    assert.equal(profile.identity.sshHostKeyDigest, testHostKeyDigest);
    assert.equal(profile.identity.sshHostPublicKey, testHostKey);
    assert.equal(profile.credentialRef, "cred-1");
    validateContract("LinuxBuildExecutorProfile", profile);
    validateContract("BuildExecutorProfile", profile);
});

test("profile assembly rejects an unsupported helper protocol version", () => {
    assert.throws(
        () => assembleLinuxProfile({
            id: "profile-1",
            revision: 1,
            kind: "linux-connector",
            facts: { ...facts, agentProtocolVersion: "99" },
            agentBinaryDigest: "b".repeat(64),
            remoteRoot: "/srv/chipdeck/runs",
            environmentRef: ref,
            networkPolicyRef: ref,
            supportedFamilies: ["yocto"],
        }),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "UnsupportedAgentProtocol",
    );
});

test("run binding validation enforces schema plus non-empty bridge fields", () => {
    assert.equal(validateExecutorRunBinding(binding), binding);
    assert.throws(
        () => validateExecutorRunBinding({ ...binding, authorityBinding: { ...authority, fencingToken: "" } }),
        (error: unknown) => error instanceof ContractError && error.code === "InvalidContract",
    );
    assert.throws(
        () => validateExecutorRunBinding({ ...binding, remoteRunId: "" }),
        (error: unknown) => error instanceof ContractError && error.code === "InvalidContract",
    );
    assert.throws(
        () => validateExecutorRunBinding({ ...binding, executorBootId: 42 }),
        (error: unknown) => error instanceof ContractError && error.code === "InvalidContract",
    );
});

test("client drives the helper lifecycle over an in-process transport", async (t) => {
    const root = makeRoot(t);
    const client = new ExecutorClient(inProcessTransport(root));
    try {
        const inspected = await client.inspect(root);
        assert.equal(inspected.identity.hostId, "machine-1");

        const prepared = await client.prepare({
            remoteRoot: root,
            remoteRunId: "run-1",
            executable: "/bin/echo",
            args: ["hi"],
            authority,
        });
        assert.equal(prepared.status, "prepared");

        const running = await client.run(root, "run-1");
        assert.equal(running.status, "running");
        await flush();
        const done = await client.status(root, "run-1");
        assert.equal(done.status, "succeeded");

        writeFileSync(join(root, "runs", "run-1", "output", "report.txt"), "bridge-artifact", "utf8");
        const artifact = await client.readArtifact({ remoteRoot: root, remoteRunId: "run-1", path: "report.txt" });
        assert.equal(Buffer.from(artifact.contentBase64, "base64").toString("utf8"), "bridge-artifact");
        assert.equal(artifact.sha256, createHash("sha256").update("bridge-artifact").digest("hex"));

        await assert.rejects(
            client.status(root, "missing"),
            (error: unknown) => error instanceof ExecutorClientError && error.code === "RunNotFound",
        );
    } finally {
        await client.close();
    }
});

test("sealed profiles round-trip through the content store by immutable reference", (t) => {
    const root = makeRoot(t);
    const store = ContentStore.create(join(root, "content"));
    t.after(() => store.close());
    const profile = assembleLinuxProfile({
        id: "profile-1",
        revision: 2,
        kind: "linux-connector",
        facts,
        agentBinaryDigest: "b".repeat(64),
        remoteRoot: "/srv/chipdeck/runs",
        environmentRef: ref,
        networkPolicyRef: ref,
        supportedFamilies: ["yocto"],
        sshHostKeyDigest: testHostKeyDigest,
        sshHostPublicKey: testHostKey,
    });
    const sealed = sealLinuxProfile(store, profile, "66666666-6666-4666-8666-666666666666");
    assert.equal(sealed.version, "2");
    assert.equal(sealed.digest, canonicalDigest(JSON.stringify(profile)));
    assert.deepEqual(loadSealedLinuxProfile(store, sealed), profile);
    assert.throws(
        () => sealLinuxProfile(store, { ...profile, agentBinaryDigest: "not-hex" }, "66666666-6666-4666-8666-666666666666"),
        (error: unknown) => error instanceof ContractError && error.code === "InvalidContract",
    );
    assert.throws(
        () => loadSealedLinuxProfile(store, { ...sealed, digest: "e".repeat(64) }),
        (error: unknown) => error instanceof ContractError && error.code === "AttachmentInvalid",
    );
});

test("client rejects mismatched response ids", async () => {
    const transport: ExecutorTransport = {
        request: async () => JSON.stringify({ id: "other", ok: true, result: {} }),
        close: async () => {},
    };
    const client = new ExecutorClient(transport);
    await assert.rejects(
        client.inspect("/work"),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "ProtocolMismatch",
    );
});

test("ssh args carry the absolute manifest and reject unsafe tokens", () => {
    const base: SshExecutorOptions = {
        destination: "jdcloud",
        nodeCommand: "/opt/node/bin/node",
        helperMainPath: "/srv/helper/main.ts",
        manifestPath: "/opt/embit/executor-manifest.json",
        nodeSha256: "1".repeat(64),
        helperSha256: "2".repeat(64),
        manifestSha256: "3".repeat(64),
        sshHostKeyDigest: testHostKeyDigest,
        sshHostPublicKey: testHostKey,
    };
    assert.deepEqual(
        buildSshArgs(base),
        [
            "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "-o", "GlobalKnownHostsFile=none", "-o", "UserKnownHostsFile=none",
            "-o", "KnownHostsCommand=none", "-o", "VerifyHostKeyDNS=no", "-o", "UpdateHostKeys=no",
            "-o", `HostKeyAlias=${testHostKeyAlias}`,
            "jdcloud", "env", "EMBIT_EXECUTOR_MANIFEST=/opt/embit/executor-manifest.json",
            "/opt/node/bin/node", "/srv/helper/main.ts",
        ],
    );
    assert.deepEqual(
        buildSshArgs({ ...base, destination: "user@example.invalid", port: 2222, identityFile: "/keys/id" }),
        [
            "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "-o", "GlobalKnownHostsFile=none", "-o", "UserKnownHostsFile=none",
            "-o", "KnownHostsCommand=none", "-o", "VerifyHostKeyDNS=no", "-o", "UpdateHostKeys=no",
            "-o", `HostKeyAlias=${testHostKeyAlias}`,
            "-p", "2222", "-i", "/keys/id",
            "user@example.invalid", "env", "EMBIT_EXECUTOR_MANIFEST=/opt/embit/executor-manifest.json",
            "/opt/node/bin/node", "/srv/helper/main.ts",
        ],
    );
    for (const invalid of [
        { ...base, manifestPath: "relative/manifest.json" },
        { ...base, manifestPath: "/opt/manifest with space.json" },
        { ...base, helperMainPath: "/srv/helper/main.ts; id" },
        { ...base, destination: "-oProxyCommand=evil" },
        { ...base, sshHostKeyDigest: "SHA256:wrong" },
    ]) {
        assert.throws(
            () => buildSshArgs(invalid),
            (error: unknown) => error instanceof ExecutorClientError
                && (error.code === "InvalidContract" || error.code === "ExecutorIdentityMismatch"),
        );
    }
});

test("SSH host key pin rejects a mismatched key algorithm and malformed digest", () => {
    const base: SshExecutorOptions = {
        destination: "jdcloud",
        nodeCommand: "/opt/node/bin/node",
        helperMainPath: "/srv/helper/main.ts",
        manifestPath: "/opt/embit/executor-manifest.json",
        nodeSha256: "1".repeat(64),
        helperSha256: "2".repeat(64),
        manifestSha256: "3".repeat(64),
        sshHostKeyDigest: testHostKeyDigest,
        sshHostPublicKey: testHostKey,
    };
    for (const pin of [
        { ...base, sshHostPublicKey: `ssh-rsa ${testHostKey.split(" ")[1]}` },
        { ...base, sshHostPublicKey: "ssh-ed25519 AQIDBA==" },
        { ...base, sshHostKeyDigest: "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" },
    ]) {
        assert.throws(
            () => buildSshArgs(pin),
            (error: unknown) => error instanceof ExecutorClientError
                && (error.code === "InvalidContract" || error.code === "ExecutorIdentityMismatch"),
        );
    }
});

test("ssh preflight args replace the helper command with sha256sum over pinned paths", () => {
    const base: SshExecutorOptions = {
        destination: "jdcloud",
        nodeCommand: "/opt/node/bin/node",
        helperMainPath: "/srv/helper/main.ts",
        manifestPath: "/opt/embit/executor-manifest.json",
        nodeSha256: "1".repeat(64),
        helperSha256: "2".repeat(64),
        manifestSha256: "3".repeat(64),
        sshHostKeyDigest: testHostKeyDigest,
        sshHostPublicKey: testHostKey,
    };
    assert.deepEqual(buildSshPreflightArgs(base), [
        "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
        "-o", "GlobalKnownHostsFile=none", "-o", "UserKnownHostsFile=none",
        "-o", "KnownHostsCommand=none", "-o", "VerifyHostKeyDNS=no", "-o", "UpdateHostKeys=no",
        "-o", `HostKeyAlias=${testHostKeyAlias}`,
        "jdcloud", "sha256sum", "--", "/opt/node/bin/node", "/srv/helper/main.ts", "/opt/embit/executor-manifest.json",
    ]);
    const good = `${base.nodeSha256}  ${base.nodeCommand}\n${base.helperSha256}  ${base.helperMainPath}\n${base.manifestSha256}  ${base.manifestPath}\n`;
    verifySshInstallPins(good, base);
    assert.throws(
        () => verifySshInstallPins(good.replace(base.helperSha256, "f".repeat(64)), base),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "ExecutorIdentityMismatch",
    );
    assert.throws(
        () => verifySshInstallPins(`${base.nodeSha256}  ${base.nodeCommand}\n`, base),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "ExecutorIdentityMismatch",
    );
    // Duplicate rows for one path fail closed even if the last row would match.
    assert.throws(
        () => verifySshInstallPins(`${"f".repeat(64)}  ${base.nodeCommand}\n` + good, base),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "ExecutorIdentityMismatch",
    );
});

test("ssh transport preflight mismatch rejects before any helper spawn", async () => {
    const base: SshExecutorOptions = {
        destination: "jdcloud",
        nodeCommand: "/opt/node/bin/node",
        helperMainPath: "/srv/helper/main.ts",
        manifestPath: "/opt/embit/executor-manifest.json",
        nodeSha256: "1".repeat(64),
        helperSha256: "2".repeat(64),
        manifestSha256: "3".repeat(64),
        sshHostKeyDigest: testHostKeyDigest,
        sshHostPublicKey: testHostKey,
    };
    const echoScript = "const rl=require('readline').createInterface({input:process.stdin});"
        + "rl.on('line',l=>{const r=JSON.parse(l);process.stdout.write(JSON.stringify({id:r.id,ok:true,result:"
        + JSON.stringify(facts) + "})+'\\n')})";
    class FakeSshTransport extends SshExecutorTransport {
        spawnCount = 0;
        preflightCalls = 0;
        preflightArgs: string[] | undefined;
        private readonly outcome: { code: number; stdout: string };
        constructor(options: SshExecutorOptions, outcome: { code: number; stdout: string }) {
            super(options);
            this.outcome = outcome;
        }
        protected override runPreflightCommand(args: string[]): Promise<{ code: number; stdout: string }> {
            this.preflightCalls++;
            this.preflightArgs = args;
            return Promise.resolve(this.outcome);
        }
        protected override spawnChild(): ChildProcess {
            this.spawnCount++;
            return spawn(process.execPath, ["-e", echoScript], { shell: false, stdio: ["pipe", "pipe", "inherit"] });
        }
    }
    const goodStdout = `${base.nodeSha256}  ${base.nodeCommand}\n${base.helperSha256}  ${base.helperMainPath}\n${base.manifestSha256}  ${base.manifestPath}\n`;

    const mismatched = new FakeSshTransport(base, { code: 0, stdout: goodStdout.replace(base.nodeSha256, "f".repeat(64)) });
    await assert.rejects(
        new ExecutorClient(mismatched).inspect("/work"),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "ExecutorIdentityMismatch",
    );
    assert.equal(mismatched.spawnCount, 0, "helper must not spawn after preflight mismatch");
    const mismatchKnownHosts = mismatched.preflightArgs?.find((arg) => arg.startsWith("UserKnownHostsFile="))?.slice("UserKnownHostsFile=".length);
    assert.ok(mismatchKnownHosts && existsSync(mismatchKnownHosts));
    assert.match(readFileSync(mismatchKnownHosts!, "utf8"), /^chipdeck-[0-9a-f]{64} ssh-ed25519 /u);
    await assert.rejects(
        new ExecutorClient(mismatched).inspect("/work"),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "ExecutorIdentityMismatch",
    );
    assert.equal(mismatched.preflightCalls, 1, "failed preflight is sticky per transport");
    assert.equal(mismatched.spawnCount, 0);
    await mismatched.close();
    assert.equal(existsSync(mismatchKnownHosts!), false, "temporary known_hosts must be removed on close");

    const refused = new FakeSshTransport(base, { code: 1, stdout: "" });
    await assert.rejects(
        new ExecutorClient(refused).inspect("/work"),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "ExecutorIdentityMismatch",
    );
    assert.equal(refused.spawnCount, 0, "helper must not spawn after preflight failure");
    await refused.close();

    const ok = new FakeSshTransport(base, { code: 0, stdout: goodStdout });
    const client = new ExecutorClient(ok);
    const inspected = await client.inspect("/work");
    assert.deepEqual(inspected, facts);
    await client.inspect("/work");
    assert.equal(ok.preflightCalls, 1, "preflight runs exactly once per transport");
    assert.equal(ok.spawnCount, 1, "helper spawns once after successful preflight");
    const okKnownHosts = ok.preflightArgs?.find((arg) => arg.startsWith("UserKnownHostsFile="))?.slice("UserKnownHostsFile=".length);
    assert.ok(okKnownHosts && existsSync(okKnownHosts));
    await ok.close();
    assert.equal(existsSync(okKnownHosts!), false, "temporary known_hosts must be removed after session close");
});

test("local transport drives the installed helper through prepare", async (t) => {
    const root = mkdtempSync(join(tmpdir(), "chipdeck-local-executor-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const repoRoot = fileURLToPath(new URL("../../../", import.meta.url));
    const distribution = buildHelperDistribution({
        sourceRoot: join(repoRoot, "packages/linux-executor"),
        outputRoot: join(root, "dist"),
    });
    const toolPath = join(root, "tool.sh");
    writeFileSync(toolPath, "#!/bin/sh\nexit 0\n", "utf8");
    const toolSha256 = createHash("sha256").update(readFileSync(toolPath)).digest("hex");
    const install = installHelperDistribution({
        distributionRoot: distribution.distributionRoot,
        targetRoot: join(root, "installed"),
        abi: "glibc-test",
        tools: [{ toolId: "tool", path: toolPath, sha256: toolSha256 }],
    });
    const transport = new LocalExecutorTransport({
        nodeCommand: process.execPath,
        helperMainPath: install.entry,
        manifestPath: install.manifestPath,
    });
    const client = new ExecutorClient(transport);
    try {
        const prepared = await client.prepare({
            remoteRoot: join(root, "remote"),
            remoteRunId: "run-local-1",
            executable: toolPath,
            args: [],
            authority,
        });
        assert.equal(prepared.status, "prepared");
        assert.equal(prepared.toolId, "tool");
    } finally {
        await client.close();
    }
});

test("executor control validates connections and runs inspect", async () => {
    let seen: ExecutorConnectionSpec | undefined;
    let closed = 0;
    const transport: ExecutorTransport = {
        request: async (line) => {
            const { id } = JSON.parse(line) as { id: string };
            return JSON.stringify({ id, ok: true, result: facts });
        },
        close: async () => { closed++; },
    };
    const deps = {
        createTransport(connection: ExecutorConnectionSpec) {
            seen = connection;
            return transport;
        },
    };
    const connection = {
        kind: "ssh" as const,
        destination: "jdcloud",
        nodeCommand: "/opt/node/bin/node",
        helperMainPath: "/srv/helper/main.ts",
        manifestPath: "/opt/embit/executor-manifest.json",
        nodeSha256: "1".repeat(64),
        helperSha256: "2".repeat(64),
        manifestSha256: "3".repeat(64),
        sshHostKeyDigest: testHostKeyDigest,
        sshHostPublicKey: testHostKey,
    };
    const result = await handleExecutorControl({
        name: "executor.inspect",
        connection,
        remoteRoot: "/srv/chipdeck/runs",
    }, deps);
    assert.deepEqual(result, facts);
    assert.equal(seen?.kind, "ssh");
    assert.equal(closed, 1);

    await assert.rejects(
        handleExecutorControl({
            name: "executor.inspect",
            connection: { ...connection, manifestPath: "relative/manifest.json" },
            remoteRoot: "/srv/chipdeck/runs",
        }, deps),
        (error: unknown) => error instanceof ContractError && error.code === "InvalidContract",
    );
    assert.equal(closed, 1, "invalid input must not create a transport");
});

test("executor control prepares and preserves helper error codes", async () => {
    let closed = 0;
    const prepared = { remoteRunId: "run-control-1", status: "prepared", toolId: "tool" };
    const transport: ExecutorTransport = {
        request: async (line) => {
            const { id } = JSON.parse(line) as { id: string };
            return JSON.stringify({ id, ok: true, result: prepared });
        },
        close: async () => { closed++; },
    };
    const control = {
        name: "executor.prepare",
        connection: {
            kind: "local" as const,
            nodeCommand: process.execPath,
            helperMainPath: "/abs/helper/main.ts",
            manifestPath: "/abs/embit/executor-manifest.json",
        },
        remoteRoot: process.cwd(),
        remoteRunId: "run-control-1",
        executable: process.execPath,
        args: [],
        authority,
    };
    const result = await handleExecutorControl(control, { createTransport: () => transport });
    assert.deepEqual(result, prepared);
    assert.equal(closed, 1);

    const failing: ExecutorTransport = {
        request: async (line) => {
            const { id } = JSON.parse(line) as { id: string };
            return JSON.stringify({ id, ok: false, error: { code: "ExecutorUnsupported", message: "not registered" } });
        },
        close: async () => { closed++; },
    };
    await assert.rejects(
        handleExecutorControl(control, { createTransport: () => failing }),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "ExecutorUnsupported",
    );
    assert.equal(closed, 2);
});

test("large ESP images reassemble under the RPC limit and reject altered parts", async () => {
    const bytes = process.env.EMBIT_TEST_MERGED_IMAGE ? readFileSync(process.env.EMBIT_TEST_MERGED_IMAGE)
        : Buffer.alloc(8 * 1024 * 1024 + 17, 42);
    const { files, metadata } = splitFirmwareOutput("merged-binary.bin", bytes);
    assert.ok(files.length >= 3);
    const binding = { tenantId: "a", taskId: "t", remoteRunId: "run1", executorId: "node1", projectId: "p",
        target: "esp32s3", inputSha256: "1".repeat(64), toolchainSha256: "2".repeat(64), path: metadata.path };
    const sha = (b: Buffer) => createHash("sha256").update(b).digest("hex");
    const manifest = Buffer.from(JSON.stringify({ schemaVersion: 1, status: "completed", ...binding, ...metadata }));
    const client = new ExecutorClient({ close: async () => {}, request: async line => {
        const { id, params: { path } } = JSON.parse(line);
        const part = path === "firmware-manifest.json" ? manifest : files.find(f => f.path === path)!.bytes;
        assert.ok(part.length <= 4 * 1024 * 1024);
        return JSON.stringify({ id, ok: true, result: { path, sha256: sha(part), size: part.length, contentBase64: part.toString("base64") } });
    } });
    const get = () => client.readFirmware({ ...binding, manifestSha256: sha(manifest), remoteRoot: "/work" });
    const result = await get();
    assert.equal(result.sha256, sha(bytes));
    assert.ok(Buffer.from(result.contentBase64, "base64").equals(bytes));
    files[0]!.bytes[0] = files[0]!.bytes[0]! ^ 1;
    await assert.rejects(get(), { code: "ProtocolMismatch" });
});

test("firmware retrieval binds admitted work and refuses a substituted self-consistent payload", async () => {
    const pack = (path: string, text: string) => ({ path, size: Buffer.byteLength(text),
        sha256: createHash("sha256").update(text).digest("hex"), contentBase64: Buffer.from(text).toString("base64") });
    const binding = { tenantId: "alice", executorId: "node1", projectId: "board", taskId: "task1", remoteRunId: "run1",
        target: "esp32s3", inputSha256: "a".repeat(64), toolchainSha256: "b".repeat(64), path: "out/app.bin" };
    let payload = pack(binding.path, "firmware");
    const manifest = pack("firmware-manifest.json", JSON.stringify({ schemaVersion: 1, status: "completed",
        ...binding, size: payload.size, sha256: payload.sha256 }));
    const expected = { ...binding, remoteRoot: "/work", manifestSha256: manifest.sha256 };
    let downloads = 0;
    const client = new ExecutorClient({ request: async line => {
        const { id, params } = JSON.parse(line);
        if (params.path === manifest.path) return JSON.stringify({ id, ok: true, result: manifest });
        downloads++;
        return JSON.stringify({ id, ok: true, result: payload });
    }, close: async () => {} });
    for (const key of [...Object.keys(binding), "manifestSha256"]) {
        await assert.rejects(client.readFirmware({ ...expected, [key]: "c".repeat(64) }), { code: "ProtocolMismatch" });
    }
    assert.equal(downloads, 0);
    const pending = client.readFirmware(expected);
    expected.target = "stm32";
    assert.deepEqual(await pending, payload);
    payload = pack(binding.path, "replaced");
    await assert.rejects(client.readFirmware({ ...expected, target: binding.target }), { code: "ProtocolMismatch" });
});

test("readArtifact rejects substituted paths, malformed payloads and corrupt bytes", async () => {
    const valid = { path: "app.bin", size: 1, contentBase64: "YQ==", sha256: createHash("sha256").update("a").digest("hex") };
    let result: unknown;
    const client = new ExecutorClient({
        request: async line => JSON.stringify({ id: JSON.parse(line).id, ok: true, result }),
        close: async () => {},
    });
    const read = () => client.readArtifact({ remoteRoot: "/work", remoteRunId: "run-1", path: valid.path });
    for (result of [null, { ...valid, path: "other.bin" }, { ...valid, size: 2 },
        { ...valid, contentBase64: "YR==" }, { ...valid, contentBase64: "Yg==" }, { ...valid, sha256: "" }]) {
        await assert.rejects(read(), { code: "ProtocolMismatch" });
    }
    result = valid;
    assert.deepEqual(await read(), valid);
});

test("executor sessions keep one transport across prepare/run/status", async () => {
    let opened = 0;
    let closed = 0;
    const methods: string[] = [];
    const transport: ExecutorTransport = {
        request: async (line) => {
            const { id, method } = JSON.parse(line) as { id: string; method: string };
            methods.push(method);
            if (method === "readArtifact") return JSON.stringify({ id, ok: true, result: {
                path: "out.txt", size: 0, contentBase64: "", sha256: createHash("sha256").digest("hex"),
            } });
            return JSON.stringify({ id, ok: true, result: { method, status: method === "status" ? "succeeded" : "ok" } });
        },
        close: async () => { closed++; },
    };
    let sequence = 0;
    const host = new ExecutorControlHost(
        { createTransport: () => { opened++; return transport; } },
        { maxSessions: 1, createSessionId: () => `session-${++sequence}` },
    );
    const connection = {
        kind: "local" as const,
        nodeCommand: process.execPath,
        helperMainPath: "/abs/helper/main.ts",
        manifestPath: "/abs/embit/executor-manifest.json",
    };
    const openedSession = await host.handle({ name: "executor.session.open", connection }) as { sessionId: string };
    assert.equal(openedSession.sessionId, "session-1");
    const prepareParams = {
        remoteRoot: process.cwd(),
        remoteRunId: "run-session-1",
        executable: process.execPath,
        args: [],
        authority,
    };
    const prepared = await host.handle({
        name: "executor.session.invoke", sessionId: "session-1", method: "prepare", params: prepareParams,
    }) as { method: string };
    assert.equal(prepared.method, "prepare");
    await host.handle({
        name: "executor.session.invoke", sessionId: "session-1", method: "run",
        params: { remoteRoot: process.cwd(), remoteRunId: "run-session-1" },
    });
    await host.handle({
        name: "executor.session.invoke", sessionId: "session-1", method: "status",
        params: { remoteRoot: process.cwd(), remoteRunId: "run-session-1" },
    });
    await host.handle({
        name: "executor.session.invoke", sessionId: "session-1", method: "cancel",
        params: { remoteRoot: process.cwd(), remoteRunId: "run-session-1", timeoutMs: 100 },
    });
    await host.handle({
        name: "executor.session.invoke", sessionId: "session-1", method: "readArtifact",
        params: { remoteRoot: process.cwd(), remoteRunId: "run-session-1", path: "out.txt" },
    });
    assert.deepEqual(methods, ["prepare", "run", "status", "cancel", "readArtifact"]);
    assert.equal(opened, 1);
    assert.equal(closed, 0);
    await assert.rejects(
        host.handle({
            name: "executor.session.invoke", sessionId: "session-1", method: "delete", params: {},
        }),
        (error: unknown) => error instanceof ContractError && error.code === "InvalidContract",
    );
    await assert.rejects(
        host.handle({
            name: "executor.session.invoke", sessionId: "missing", method: "status",
            params: { remoteRoot: process.cwd(), remoteRunId: "run-session-1" },
        }),
        (error: unknown) => error instanceof ContractError && error.code === "InvalidContract",
    );
    await host.handle({ name: "executor.session.close", sessionId: "session-1" });
    assert.equal(closed, 1);

    const second = await host.handle({ name: "executor.session.open", connection }) as { sessionId: string };
    assert.equal(second.sessionId, "session-2");
    await assert.rejects(
        host.handle({ name: "executor.session.open", connection }),
        (error: unknown) => error instanceof ContractError && error.code === "ResourceBusy",
    );
    assert.equal(opened, 2, "limit rejection must not create a transport");
    await host.closeAll();
    assert.equal(closed, 2);
});

test("E19 artifact chunks stay bound to one sequential verified read per session", async t => {
    const step = 384 * 1024;
    const bytes = Buffer.alloc(3 * step + 5, 0xfa);
    const hash = (data: Buffer) => createHash("sha256").update(data).digest("hex");
    let reads = 0;
    const host = new ExecutorControlHost({ createTransport: () => ({
        request: async line => {
            const { id, method, params } = JSON.parse(line);
            assert.equal(method, "readArtifact");
            assert.equal("offset" in params, false);
            reads++;
            const data = params.path === "empty" ? Buffer.alloc(0) : bytes;
            return JSON.stringify({ id, ok: true, result: { path: params.path, size: data.length,
                sha256: hash(data), contentBase64: data.toString("base64") } });
        },
        close: async () => {},
    }) });
    t.after(() => host.closeAll());
    const open = async () => (await host.handle({ name: "executor.session.open", connection: {
        kind: "local", nodeCommand: process.execPath, helperMainPath: process.execPath, manifestPath: process.execPath,
    } }) as { sessionId: string }).sessionId;
    const sessionId = await open();
    const other = await open();
    const target = { remoteRoot: process.cwd(), remoteRunId: "run-a", path: "image.bin" };
    const read = (offset: number, extra = {}, id = sessionId) => host.handle({
        name: "executor.session.invoke", sessionId: id, method: "readArtifactChunk", params: { ...target, offset, ...extra },
    });
    const invalid = (error: unknown) => error instanceof ContractError && error.code === "InvalidContract";
    for (const offset of [-step, 0.5, 1, step, Number.MAX_SAFE_INTEGER]) await assert.rejects(read(offset), invalid);
    await assert.rejects(read(0, { length: 10 }), invalid);
    assert.equal(reads, 0);
    for (let offset = 0; offset < bytes.length; offset += step) {
        const pending = read(offset);
        if (offset === 0) await assert.rejects(read(0), (e: unknown) => e instanceof ContractError && e.code === "ResourceBusy");
        const result = await pending;
        const data = bytes.subarray(offset, offset + step);
        assert.ok(Buffer.byteLength(JSON.stringify({ result })) < MAX_FRAME_BYTES);
        assert.deepEqual(result, { path: target.path, remoteRunId: target.remoteRunId, offset, size: bytes.length,
            sha256: hash(bytes), contentBase64: data.toString("base64"), chunkSha256: hash(data) });
        if (!offset) await assert.rejects(read(step, {}, other), invalid);
    }
    assert.equal(reads, 1);
    await assert.rejects(read(step * 4), invalid);
    for (const change of [{ remoteRunId: "run-b" }, { path: "other" }, { remoteRoot: tmpdir() }, { offset: step * 2 }, { offset: 0 }]) {
        await read(0);
        await assert.rejects(read(step, change), invalid);
        await assert.rejects(read(step), invalid);
    }
    const emptyHash = hash(Buffer.alloc(0));
    assert.deepEqual(await read(0, { path: "empty" }), { path: "empty", remoteRunId: "run-a", offset: 0,
        size: 0, sha256: emptyHash, contentBase64: "", chunkSha256: emptyHash });
});

test("executor session persists real terminal state after run", async (t) => {
    const root = mkdtempSync(join(tmpdir(), "chipdeck-exec-session-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const repoRoot = fileURLToPath(new URL("../../../", import.meta.url));
    const distribution = buildHelperDistribution({
        sourceRoot: join(repoRoot, "packages/linux-executor"),
        outputRoot: join(root, "dist"),
    });
    const toolPath = process.execPath;
    const toolSha256 = createHash("sha256").update(readFileSync(toolPath)).digest("hex");
    const install = installHelperDistribution({
        distributionRoot: distribution.distributionRoot,
        targetRoot: join(root, "installed"),
        abi: "glibc-test",
        tools: [{ toolId: "node", path: toolPath, sha256: toolSha256 }],
    });
    const host = new ExecutorControlHost({
        createTransport: (connection) => new LocalExecutorTransport(connection),
    });
    const remoteRoot = join(root, "remote");
    try {
        const session = await host.handle({
            name: "executor.session.open",
            connection: {
                kind: "local",
                nodeCommand: process.execPath,
                helperMainPath: install.entry,
                manifestPath: install.manifestPath,
            },
        }) as { sessionId: string };
        await host.handle({
            name: "executor.session.invoke",
            sessionId: session.sessionId,
            method: "prepare",
            params: {
                remoteRoot,
                remoteRunId: "run-terminal-1",
                executable: toolPath,
                args: ["-e", "setTimeout(() => process.exit(0), 50)"],
                authority,
            },
        });
        await host.handle({
            name: "executor.session.invoke",
            sessionId: session.sessionId,
            method: "run",
            params: { remoteRoot, remoteRunId: "run-terminal-1" },
        });
        let status = { status: "running", exitCode: null as number | null };
        const deadline = Date.now() + 5000;
        while (status.status === "running" && Date.now() < deadline) {
            // Real child-process exit; fake timers cannot advance the helper's child.
            await delay(50);
            status = await host.handle({
                name: "executor.session.invoke",
                sessionId: session.sessionId,
                method: "status",
                params: { remoteRoot, remoteRunId: "run-terminal-1" },
            }) as { status: string; exitCode: number | null };
        }
        assert.equal(status.status, "succeeded");
        assert.equal(status.exitCode, 0);
        const bytes = Buffer.alloc(1179653, 0x91);
        writeFileSync(join(remoteRoot, "runs", "run-terminal-1", "output", "large.bin"), bytes);
        const parts: Buffer[] = [];
        for (let offset = 0; offset < bytes.length; offset += 384 * 1024) {
            const chunk = await host.handle({ name: "executor.session.invoke", sessionId: session.sessionId,
                method: "readArtifactChunk", params: { remoteRoot, remoteRunId: "run-terminal-1", path: "large.bin", offset },
            }) as { contentBase64: string };
            parts.push(Buffer.from(chunk.contentBase64, "base64"));
        }
        assert.deepEqual(Buffer.concat(parts), bytes);
    } finally {
        await host.closeAll();
    }
});

test("local transport close kills a child that ignores stdin EOF", async (t) => {
    const root = mkdtempSync(join(tmpdir(), "chipdeck-close-timeout-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const script = join(root, "hang.mjs");
    const pidFile = join(root, "hang.pid");
    writeFileSync(script, [
        "import { writeFileSync } from 'node:fs';",
        "process.stdin.resume();",
        "process.on('SIGTERM', () => {});",
        "setInterval(() => {}, 1000);",
        "writeFileSync(process.env.HANG_PID_FILE, String(process.pid));",
        "",
    ].join("\n"), "utf8");
    const transport = new LocalExecutorTransport({
        nodeCommand: process.execPath,
        helperMainPath: script,
        manifestPath: "/abs/executor-manifest.json",
        env: { HANG_PID_FILE: pidFile },
    }, 100);
    const pending = transport.request("{}").catch(() => undefined);
    const spawnDeadline = Date.now() + 3000;
    // Real child process lifecycle; fake timers cannot advance it.
    while (!existsSync(pidFile) && Date.now() < spawnDeadline) await delay(20);
    assert.equal(existsSync(pidFile), true, "hanging child did not start");
    const started = Date.now();
    await transport.close();
    const elapsed = Date.now() - started;
    await pending;
    assert.ok(elapsed < 3000, `bounded close took ${elapsed}ms`);
    await transport.close();
});

test("inspect composes, seals and reloads a Linux profile", async (t) => {
    const { store } = sealedProfileStore(t);
    const transport: ExecutorTransport = {
        request: async (line) => {
            const { id } = JSON.parse(line) as { id: string };
            return JSON.stringify({ id, ok: true, result: facts });
        },
        close: async () => {},
    };
    const result = await inspectLinuxProfile(new ExecutorClient(transport), store, {
        id: "profile-inspected",
        revision: 1,
        kind: "linux-connector",
        remoteRoot: "/srv/chipdeck/runs",
        agentBinaryDigest: "b".repeat(64),
        credentialRef: "cred-1",
        environmentRef: ref,
        networkPolicyRef: ref,
        supportedFamilies: ["yocto", "buildroot"],
        sourceId: "66666666-6666-4666-8666-666666666666",
        sshHostKeyDigest: testHostKeyDigest,
        sshHostPublicKey: testHostKey,
    });
    assert.equal(result.profile.identity.hostId, facts.identity.hostId);
    assert.equal(result.profile.identity.bootId, facts.identity.bootId);
    assert.equal(result.sealed.version, "1");
    assert.deepEqual(loadSealedLinuxProfile(store, result.sealed), result.profile);
});

function testCompletionAuthority() {
    const { publicKey, privateKey } = generateKeyPairSync("ed25519");
    const proofs = new Map<string, CompletionProof>();
    return {
        publicKey, proofFor: async (runId: string) => proofs.get(runId),
        issue<T>(decision: DispatchDecision, run: ExecutorRunBinding, executable: string, receipt: T) {
            const issuedAt = Date.now();
            const validity = { issuedAt, expiresAt: issuedAt + 60_000 };
            const payload = completionPayload(decision, run, { executable, args: [] }, receipt, validity);
            proofs.set(decision.runId, { ...validity, signature: sign(null, payload, privateKey).toString("base64") });
            return receipt;
        },
    };
}

test("ERC findings survive exit 5 only for the bound project and exact report", async t => {
    const { root, store, sealed, profile } = sealedProfileStore(t, true);
    const run = dispatchBinding(sealed);
    const plan = { tenantId: "alice", taskId: "check", projectId: "board", toolchainSha256: "f".repeat(64),
        projectSha256: "a".repeat(64), source: "root.kicad_sch", version: "10.0.9", path: "root.erc.json" };
    const bytes = Buffer.from(JSON.stringify({ $schema: "https://schemas.kicad.org/erc.v1.json", source: plan.source,
        kicad_version: plan.version, included_severities: ["error", "warning"], ignored_checks: [], sheets: [{ path: "/",
            violations: [{ type: "pin_not_connected", description: "U1", severity: "error", items: [] }] }] }));
    const sha256 = createHash("sha256").update(bytes).digest("hex");
    let reads = 0;
    let exitCode = 5;
    const client = new ExecutorClient({ close: async () => {}, request: async line => {
        const { id, method, params } = JSON.parse(line);
        if (method === "readArtifact") reads++;
        const result = method === "inspect" ? facts : method === "readArtifact" ?
            { path: params.path, size: bytes.length, contentBase64: bytes.toString("base64"), sha256 }
            : { status: exitCode ? "failed" : "succeeded", exitCode, remoteRunId: run.remoteRunId, executable: "/verify", args: [], authority };
        return JSON.stringify({ id, ok: true, result });
    } });
    const dispatch = (projectSha256 = plan.projectSha256, outputSha256 = sha256) => {
        const completionAuthority = testCompletionAuthority();
        const pool = new E19DispatchPool([{ id: profile.id, available: true, productAdmitted: true,
            activeTasks: 0, maxTasks: 1, capabilities: ["kicad-erc"] }], { productDispatchEnabled: true, completionAuthority });
        pool.enqueue({ id: plan.taskId, tenantId: plan.tenantId, inputSha256: ref.digest, capability: "kicad-erc" });
        return pool.runNext(async decision => {
            run.remoteRunId = decision.runId;
            return [client, store, run, { executable: "/verify", args: [] }, { remoteRoot: root, expectedFencingToken: authority.fencingToken,
                erc: { plan, currentFencingToken: () => authority.fencingToken, verifiedCompletion: async () => completionAuthority.issue(decision, run, "/verify", { ...plan,
                    projectSha256, outputSha256, executorId: profile.id, remoteRunId: decision.runId, inputSha256: ref.digest,
                    status: exitCode ? "violations" as const : "clean" as const }) } }];
        });
    };
    await assert.rejects(dispatch("b".repeat(64)), { code: "ProtocolMismatch" });
    assert.equal(reads, 0);
    await assert.rejects(dispatch(plan.projectSha256, "0".repeat(64)), { code: "ProtocolMismatch" });
    const completed = (await dispatch())!.result;
    assert.equal(completed.final.status, "failed");
    assert.equal(completed.erc?.data.errors, 1);
    assert.equal(completed.erc?.report.digest, sha256);
    exitCode = 4;
    assert.equal((await dispatch())!.result.erc, undefined);
    assert.equal(reads, 2);
    exitCode = 0;
    await assert.rejects(dispatch(), { code: "ProtocolMismatch" });
});

test("simulation only returns structured data for the authorized tenant and log", async t => {
    const { root, store, sealed, profile } = sealedProfileStore(t, true);
    const run = dispatchBinding(sealed);
    const plan = { tenantId: "alice", taskId: "op1", projectId: "board", toolchainSha256: "f".repeat(64) };
    const bytes = Buffer.from("Doing analysis at TEMP = 27 and TNOM = 27\nNo. of Data Rows : 1\nNode Voltage\nout 1.65\nSource Current\nv1#branch -1.65e-3\nTotal analysis time (seconds) = 0");
    const sha256 = createHash("sha256").update(bytes).digest("hex");
    let reads = 0;
    const client = new ExecutorClient({ close: async () => {}, request: async line => {
        const { id, method, params } = JSON.parse(line);
        if (method === "readArtifact") reads++;
        const result = method === "inspect" ? facts : method === "readArtifact" ?
            { path: params.path, size: bytes.length, contentBase64: bytes.toString("base64"), sha256 }
            : { status: "succeeded", exitCode: 0, remoteRunId: run.remoteRunId, executable: "/op", args: [], authority };
        return JSON.stringify({ id, ok: true, result });
    } });
    const dispatch = (tenantId: string, outputSha256: string) => dispatchLinuxRun(client, store, run,
        { executable: "/op", args: [] }, { remoteRoot: root, expectedFencingToken: authority.fencingToken,
            simulation: { plan, currentFencingToken: () => authority.fencingToken,
                verifiedCompletion: async () => ({ ...plan, tenantId, outputSha256, executorId: profile.id,
                    remoteRunId: run.remoteRunId, inputSha256: ref.digest }) } });
    await assert.rejects(dispatch("bob", sha256), { code: "ProtocolMismatch" });
    assert.equal(reads, 0);
    await assert.rejects(dispatch("alice", "0".repeat(64)), { code: "ProtocolMismatch" });
    const result = (await dispatch("alice", sha256)).simulation!;
    assert.equal(result.log.digest, sha256);
    assert.equal(result.data.voltages[0].value, 1.65);
    assert.equal(result.data.measured, false);

    const completionAuthority = testCompletionAuthority();
    const pool = new E19DispatchPool([{ id: profile.id, available: true, productAdmitted: true,
        activeTasks: 0, maxTasks: 2, capabilities: ["ngspice"] }], { productDispatchEnabled: true, completionAuthority });
    for (const id of ["other", plan.taskId]) pool.enqueue({ id, tenantId: plan.tenantId, inputSha256: ref.digest, capability: "ngspice" });
    const next = () => pool.runNext(async decision => {
        run.remoteRunId = decision.runId;
        return [client, store, run, { executable: "/op", args: [] }, {
            remoteRoot: root, expectedFencingToken: authority.fencingToken,
            simulation: { plan, currentFencingToken: () => authority.fencingToken,
                verifiedCompletion: async () => completionAuthority.issue(decision, run, "/op", { ...plan, outputSha256: sha256, executorId: profile.id,
                    remoteRunId: decision.runId, inputSha256: ref.digest }) },
        }];
    });
    await assert.rejects(next(), /does not match pool reservation/u);
    assert.equal(pool.assignment("alice", "other")?.state, "dispatched");
    const dispatched = await next();
    assert.equal(dispatched?.result.simulation?.log.digest, sha256);
    assert.equal(dispatched?.result.final.remoteRunId, pool.assignment("alice", plan.taskId)?.runId);
    assert.equal(await next(), undefined);
});

test("E19 recovers only the original run after lost ACK and requires proof before importing firmware", async t => {
    const { root, store, sealed, profile } = sealedProfileStore(t, true);
    let clock = Date.now();
    t.mock.method(Date, "now", () => clock);
    const queueDirectory = mkdtempSync(join(tmpdir(), "chipdeck-recovery-"));
    const file = join(queueDirectory, "dispatch.db");
    let database = new DatabaseSync(file);
    t.after(() => {
        if (database.isOpen) database.close();
        rmSync(queueDirectory, { recursive: true });
    });
    const completionAuthority = testCompletionAuthority();
    const open = () => new E19DispatchPool([{ id: profile.id, available: true, productAdmitted: true,
        activeTasks: 0, maxTasks: 1, capabilities: ["esp32"] }], { database, productDispatchEnabled: true, completionAuthority });
    const pool = open();
    const plan = { tenantId: "alice", taskId: "build", projectId: "board", target: "esp32s3",
        path: "app.bin", toolchainSha256: "f".repeat(64) };
    pool.enqueue({ id: plan.taskId, tenantId: plan.tenantId, inputSha256: ref.digest, capability: "esp32" });
    const pack = (path: string, data: string) => ({ path, size: Buffer.byteLength(data),
        sha256: createHash("sha256").update(data).digest("hex"), contentBase64: Buffer.from(data).toString("base64") });
    let app = pack(plan.path, "firmware");
    const calls: string[] = [];
    let mode = "lost";
    const resolve = async (decision: DispatchDecision): Promise<Parameters<typeof dispatchLinuxRun>> => {
        const run = { ...dispatchBinding(sealed), remoteRunId: decision.runId };
        if (mode === "claim") run.processClaimId = "another-claim";
        const identity = { ...plan, executorId: profile.id, remoteRunId: decision.runId, inputSha256: ref.digest };
        const manifest = pack("firmware-manifest.json", JSON.stringify({ ...identity, schemaVersion: 1,
            status: "completed", size: app.size, sha256: app.sha256 }));
        const receipt = { ...identity, manifestSha256: manifest.sha256, remoteRoot: root };
        const client = new ExecutorClient({ close: async () => {}, request: async line => {
            const { id, method, params } = JSON.parse(line);
            calls.push(method);
            if (method === "run") throw new Error("lost ACK");
            if (method === "status" && mode === "foreign failure") {
                return JSON.stringify({ id, ok: true, result: { status: "failed", exitCode: 1, remoteRunId: "other",
                    executable: "/build", args: [], authority } });
            }
            if (mode === "expire" && params.path === app.path) clock += 60_000;
            const result = method === "inspect" ? facts : method === "readArtifact" ? (params.path === app.path ? app : manifest)
                : { status: "succeeded", exitCode: 0, remoteRunId: decision.runId, executable: "/build", args: [], authority };
            return JSON.stringify({ id, ok: true, result });
        } });
        return [client, store, run, { executable: "/build", args: [] }, { remoteRoot: root,
            expectedFencingToken: authority.fencingToken, firmware: { plan, currentFencingToken: () => authority.fencingToken,
                verifiedCompletion: async () => {
                    if (mode !== "missing") completionAuthority.issue(decision, run, mode === "wrong" ? "/other" : "/build", receipt);
                    return receipt;
                } } }];
    };
    await assert.rejects(pool.runNext(resolve), /lost ACK/);
    database.close();
    database = new DatabaseSync(file);
    const recovered = open();
    const retry = () => recovered.recover(plan.tenantId, plan.taskId, resolve);
    mode = "claim";
    await assert.rejects(retry(), /binding/);
    assert.deepEqual(calls, ["inspect", "prepare", "run"]);
    for (mode of ["foreign failure", "missing", "wrong"]) {
        await assert.rejects(retry(), { code: "ProtocolMismatch" });
        assert.equal(calls.includes("readArtifact"), false);
        assert.equal(store.records().length, 1);
    }
    mode = "expire";
    await assert.rejects(retry(), /expired during import/);
    assert.equal(store.records().length, 1);
    mode = "ok";
    const imported = (await retry())!.result.firmware!;
    assert.equal(imported.digest, app.sha256);
    assert.deepEqual((await retry())?.result.firmware, imported);
    app = pack(plan.path, "changed");
    await assert.rejects(retry(), { code: "OperationConflict" });
    assert.equal(store.records().length, 2);
    assert.equal(Buffer.from(store.get(imported)).toString(), "firmware");
    assert.equal(calls.filter(method => method === "run").length, 1);
    assert.equal(calls.filter(method => method === "prepare").length, 1);
    assert.equal(recovered.snapshot()[0].state, "dispatched", "import does not establish process tree termination");
});

test("dispatch seals only the firmware authorized by a still-live completion receipt", async t => {
    const { root, store, sealed, profile } = sealedProfileStore(t, true);
    const run = dispatchBinding(sealed);
    const plan = { tenantId: "alice", taskId: "build1", projectId: "board", target: "esp32s3",
        path: "app.bin", toolchainSha256: "f".repeat(64) };
    const pack = (path: string, data: string) => ({ path, size: Buffer.byteLength(data),
        sha256: createHash("sha256").update(data).digest("hex"), contentBase64: Buffer.from(data).toString("base64") });
    const app = pack(plan.path, "test firmware");
    const expected = { ...plan, executorId: profile.id, remoteRunId: run.remoteRunId, inputSha256: ref.digest };
    const manifest = pack("firmware-manifest.json", JSON.stringify({ ...expected, schemaVersion: 1,
        status: "completed", size: app.size, sha256: app.sha256 }));
    let mode = "missing";
    let token = authority.fencingToken;
    let reads = 0;
    let calls = 0;
    const client = new ExecutorClient({ close: async () => {}, request: async line => {
        calls++;
        const { id, method, params } = JSON.parse(line);
        if (method === "readArtifact") reads++;
        if (mode === "stale" && params.path === app.path) token = "next";
        const result = method === "inspect" ? facts : method === "readArtifact" ? (params.path === app.path ? app : manifest)
            : { status: "succeeded", exitCode: 0, remoteRunId: run.remoteRunId, executable: "/build", args: [], authority };
        return JSON.stringify({ id, ok: true, result });
    } });
    const dispatch = () => dispatchLinuxRun(client, store, run, { executable: "/build", args: [] }, {
        remoteRoot: root, expectedFencingToken: authority.fencingToken, firmware: { plan,
            currentFencingToken: () => token,
            verifiedCompletion: async () => mode === "missing" ? undefined : { ...expected, remoteRoot: root,
                tenantId: mode === "foreign" ? "bob" : plan.tenantId, manifestSha256: manifest.sha256 },
        },
    });
    token = "expired";
    await assert.rejects(dispatch(), { code: "OperationConflict" });
    assert.equal(calls, 0);
    token = authority.fencingToken;
    await assert.rejects(dispatch(), { code: "ProtocolMismatch" });
    mode = "foreign";
    await assert.rejects(dispatch(), { code: "ProtocolMismatch" });
    assert.equal(reads, 0);
    mode = "stale";
    await assert.rejects(dispatch(), { code: "OperationConflict" });
    assert.equal(store.records().length, 1);
    mode = "ok";
    token = authority.fencingToken;
    const result = await dispatch();
    assert.equal(result.firmware?.digest, app.sha256);
    assert.equal(Buffer.from(store.get(result.firmware!)).toString(), "test firmware");
});

test("dispatch runs echo to completion through the sealed profile", async (t) => {
    const { root, store, profile, sealed } = sealedProfileStore(t, true);
    const transport = countingTransport(inProcessTransport(root));
    const client = new ExecutorClient(transport);
    const result = await dispatchLinuxRun(
        client,
        store,
        dispatchBinding(sealed),
        { executable: "/bin/echo", args: ["dispatch-hello"] },
        { remoteRoot: root, expectedFencingToken: "token-1", sleep: async () => {}, timeoutMs: 5000 },
    );
    assert.equal(result.timedOut, false);
    assert.equal(result.final.status, "succeeded");
    assert.equal(result.profile.id, profile.id);
    assert.equal(transport.calls > 0, true);
});

test("dispatch inspects the connected executor before prepare and run", async (t) => {
    const { root, store, profile, sealed } = sealedProfileStore(t, true, true);
    const methods: string[] = [];
    const liveFacts = {
        ...facts,
        identity: { ...facts.identity, distributionId: undefined },
        filesystem: { ...facts.filesystem, freeBytes: facts.filesystem.freeBytes - 4096 },
    };
    const transport: ExecutorTransport = {
        request: async (line) => {
            const { id, method } = JSON.parse(line) as { id: string; method: string };
            methods.push(method);
            const result = method === "inspect"
                ? liveFacts
                : method === "status"
                    ? { status: "succeeded", exitCode: 0, remoteRunId: "run-dispatch-1", executable: "/bin/echo", args: [], authority }
                    : { status: method === "prepare" ? "prepared" : "running" };
            return JSON.stringify({ id, ok: true, result });
        },
        close: async () => {},
    };
    const result = await dispatchLinuxRun(
        new ExecutorClient(transport),
        store,
        dispatchBinding(sealed),
        { executable: "/bin/echo", args: [] },
        { remoteRoot: root, expectedFencingToken: "token-1", sleep: async () => {} },
    );
    assert.equal(result.profile.id, profile.id);
    assert.deepEqual(methods, ["inspect", "prepare", "run", "status"]);
});

test("dispatch snapshots binding, command and root before inspect awaits", async (t) => {
    const { root, store, sealed } = sealedProfileStore(t, true);
    const requests: Array<{ method: string; params: Record<string, unknown> }> = [];
    const transport: ExecutorTransport = {
        request: async (line) => {
            const request = JSON.parse(line) as { id: string; method: string; params: Record<string, unknown> };
            requests.push(request);
            const result = request.method === "inspect"
                ? facts
                : request.method === "status"
                    ? { status: "succeeded", exitCode: 0, remoteRunId: "run-dispatch-1", executable: "/bin/echo", args: ["original"], authority }
                    : { status: request.method === "prepare" ? "prepared" : "running" };
            return JSON.stringify({ id: request.id, ok: true, result });
        },
        close: async () => {},
    };
    const runBinding = dispatchBinding(sealed);
    const runSpec = { executable: "/bin/echo", args: ["original"] };
    const options = { remoteRoot: root, expectedFencingToken: "token-1", sleep: async () => {} };
    const pending = dispatchLinuxRun(new ExecutorClient(transport), store, runBinding, runSpec, options);
    runBinding.remoteRunId = "mutated-run";
    runBinding.authorityBinding.fencingToken = "mutated-token";
    runSpec.executable = "/bin/sh";
    runSpec.args[0] = "mutated";
    options.remoteRoot = `${root}/mutated`;
    await pending;

    assert.deepEqual(requests.map(request => request.method), ["inspect", "prepare", "run", "status"]);
    assert.equal(requests[0]?.params.remoteRoot, root);
    assert.equal(requests[1]?.params.remoteRoot, root);
    assert.equal(requests[1]?.params.remoteRunId, "run-dispatch-1");
    assert.equal(requests[1]?.params.executable, "/bin/echo");
    assert.deepEqual(requests[1]?.params.args, ["original"]);
    assert.equal(requests[1]?.params.authority && (requests[1].params.authority as { fencingToken: string }).fencingToken, "token-1");
    assert.equal(requests[2]?.params.remoteRoot, root);
    assert.equal(requests[2]?.params.remoteRunId, "run-dispatch-1");
    assert.equal(requests[3]?.params.remoteRoot, root);
    assert.equal(requests[3]?.params.remoteRunId, "run-dispatch-1");
});

test("dispatch rejects connected identity and filesystem drift before prepare or run", async (t) => {
    const { root, store, sealed } = sealedProfileStore(t, true);
    const mutations: Array<[string, (current: InspectFacts) => InspectFacts]> = [
        ["protocol", (current) => ({ ...current, agentProtocolVersion: "2" })],
        ["hostId", (current) => ({ ...current, identity: { ...current.identity, hostId: "other-host" } })],
        ["bootId", (current) => ({ ...current, identity: { ...current.identity, bootId: "other-boot" } })],
        ["userId", (current) => ({ ...current, identity: { ...current.identity, userId: "other-user" } })],
        ["changed distributionId", (current) => ({ ...current, identity: { ...current.identity, distributionId: "other-distro" } })],
        ["distributionId", (current) => ({ ...current, identity: { ...current.identity, distributionId: undefined } })],
        ["empty distributionId", (current) => ({ ...current, identity: { ...current.identity, distributionId: "" } })],
        ["filesystem identity", (current) => ({ ...current, filesystem: { ...current.filesystem, identity: "other-fs" } })],
        ["case sensitivity", (current) => ({ ...current, filesystem: { ...current.filesystem, caseSensitive: false } })],
        ["symlink support", (current) => ({ ...current, filesystem: { ...current.filesystem, symlinks: false } })],
        ["unix modes", (current) => ({ ...current, filesystem: { ...current.filesystem, unixModes: false } })],
        ["missing filesystem semantic", (current) => {
            const changed = structuredClone(current);
            Reflect.deleteProperty(changed.filesystem, "symlinks");
            return changed;
        }],
    ];
    for (const field of ["hostId", "bootId", "userId"]) {
        mutations.push([`missing ${field}`, (current) => {
            const changed = structuredClone(current);
            Reflect.deleteProperty(changed.identity, field);
            return changed;
        }]);
    }

    for (const [label, mutate] of mutations) {
        const methods: string[] = [];
        const changedFacts = mutate(facts);
        const transport: ExecutorTransport = {
            request: async (line) => {
                const { id, method } = JSON.parse(line) as { id: string; method: string };
                methods.push(method);
                return JSON.stringify({ id, ok: true, result: changedFacts });
            },
            close: async () => {},
        };
        await assert.rejects(
            dispatchLinuxRun(
                new ExecutorClient(transport),
                store,
                dispatchBinding(sealed),
                { executable: "/bin/echo", args: [] },
                { remoteRoot: root, expectedFencingToken: "token-1", sleep: async () => {} },
            ),
            (error: unknown) => error instanceof ExecutorClientError && error.code === (
                label === "protocol" ? "UnsupportedAgentProtocol"
                    : label.includes("filesystem") || label.includes("sensitivity") || label.includes("symlink") || label === "unix modes"
                        ? "FilesystemSemanticsUnsupported"
                        : "ExecutorIdentityMismatch"
            ),
            label,
        );
        assert.deepEqual(methods, ["inspect"], `${label} must fail before prepare/run`);
    }

    const missingFactsMethods: string[] = [];
    const missingFactsTransport: ExecutorTransport = {
        request: async (line) => {
            const { id, method } = JSON.parse(line) as { id: string; method: string };
            missingFactsMethods.push(method);
            return JSON.stringify({ id, ok: true, result: null });
        },
        close: async () => {},
    };
    await assert.rejects(
        dispatchLinuxRun(
            new ExecutorClient(missingFactsTransport),
            store,
            dispatchBinding(sealed),
            { executable: "/bin/echo", args: [] },
            { remoteRoot: root, expectedFencingToken: "token-1", sleep: async () => {} },
        ),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "ProtocolMismatch",
    );
    assert.deepEqual(missingFactsMethods, ["inspect"], "missing inspect facts must fail before prepare/run");

    const methods: string[] = [];
    const transport: ExecutorTransport = {
        request: async (line) => {
            const { id, method } = JSON.parse(line) as { id: string; method: string };
            methods.push(method);
            return JSON.stringify({ id, ok: true, result: facts });
        },
        close: async () => {},
    };
    await assert.rejects(
        dispatchLinuxRun(
            new ExecutorClient(transport),
            store,
            { ...dispatchBinding(sealed), executorBootId: "stale-boot" },
            { executable: "/bin/echo", args: [] },
            { remoteRoot: root, expectedFencingToken: "token-1", sleep: async () => {} },
        ),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "ExecutorIdentityMismatch",
    );
    assert.deepEqual(methods, [], "binding boot mismatch must fail before inspect/prepare/run");

    const rootMethods: string[] = [];
    const rootTransport: ExecutorTransport = {
        request: async (line) => {
            const { id, method } = JSON.parse(line) as { id: string; method: string };
            rootMethods.push(method);
            return JSON.stringify({ id, ok: true, result: facts });
        },
        close: async () => {},
    };
    await assert.rejects(
        dispatchLinuxRun(
            new ExecutorClient(rootTransport),
            store,
            dispatchBinding(sealed),
            { executable: "/bin/echo", args: [] },
            { remoteRoot: `${root}/different-root`, expectedFencingToken: "token-1", sleep: async () => {} },
        ),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "ExecutorIdentityMismatch",
    );
    assert.deepEqual(rootMethods, [], "root mismatch must fail before inspect/prepare/run");
});

test("dispatch rejects fencing mismatch and tampered profile references before touching the transport", async (t) => {
    const { root, store, sealed } = sealedProfileStore(t, true);
    const transport = countingTransport(inProcessTransport(root));
    const client = new ExecutorClient(transport);
    await assert.rejects(
        dispatchLinuxRun(
            client,
            store,
            dispatchBinding(sealed),
            { executable: "/bin/echo", args: [] },
            { remoteRoot: root, expectedFencingToken: "token-rotated", sleep: async () => {} },
        ),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "OperationConflict",
    );
    await assert.rejects(
        dispatchLinuxRun(
            client,
            store,
            dispatchBinding({ ...sealed, digest: "e".repeat(64) }),
            { executable: "/bin/echo", args: [] },
            { remoteRoot: root, expectedFencingToken: "token-1", sleep: async () => {} },
        ),
        (error: unknown) => error instanceof ContractError && error.code === "AttachmentInvalid",
    );
    assert.equal(transport.calls, 0);
});

test("dispatch surfaces an unregistered executable as ExecutorUnsupported", async (t) => {
    const { root, store, sealed } = sealedProfileStore(t, true);
    const transport = countingTransport(inProcessTransport(root));
    const client = new ExecutorClient(transport);
    await assert.rejects(
        dispatchLinuxRun(
            client,
            store,
            dispatchBinding(sealed),
            { executable: "/bin/sh", args: [] },
            { remoteRoot: root, expectedFencingToken: "token-1", sleep: async () => {}, timeoutMs: 5000 },
        ),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "ExecutorUnsupported",
    );
    assert.equal(transport.calls, 2);
});

test("dispatch reports timeout with the run still running", async (t) => {
    const { root, store, sealed } = sealedProfileStore(t, true);
    const runner = new HangingRunner();
    const client = new ExecutorClient(inProcessTransport(root, runner));
    let nowMs = 0;
    const result = await dispatchLinuxRun(
        client,
        store,
        dispatchBinding(sealed),
        { executable: "/usr/bin/sleep", args: ["30"] },
        {
            remoteRoot: root,
            expectedFencingToken: "token-1",
            timeoutMs: 1000,
            pollIntervalMs: 250,
            sleep: async (milliseconds) => { nowMs += milliseconds; },
            now: () => nowMs,
        },
    );
    assert.equal(result.timedOut, true);
    assert.equal(result.final.status, "running");
});
