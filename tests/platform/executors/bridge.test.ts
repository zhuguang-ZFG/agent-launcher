import assert from "node:assert/strict";
import { spawn, type ChildProcess } from "node:child_process";
import { createHash } from "node:crypto";
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test, type TestContext } from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";
import { ContractError, validateContract } from "../../../packages/contracts/src/index.ts";
import { canonicalDigest } from "../../../packages/contracts/src/index.ts";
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
import { dispatchLinuxRun } from "../../../packages/workspace-service/src/executors/dispatch.ts";
import { ContentStore } from "../../../packages/workspace-service/src/content/store.ts";

const ref = {
    id: "11111111-1111-4111-8111-111111111111",
    version: "1",
    digest: "a".repeat(64),
};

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
        sshHostKeyDigest: "c".repeat(64),
    });
    assert.equal(profile.identity.hostId, "machine-1");
    assert.equal(profile.identity.distributionId, "ubuntu");
    assert.equal(profile.identity.sshHostKeyDigest, "c".repeat(64));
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
    };
    assert.deepEqual(
        buildSshArgs(base),
        [
            "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "jdcloud", "env", "EMBIT_EXECUTOR_MANIFEST=/opt/embit/executor-manifest.json",
            "/opt/node/bin/node", "/srv/helper/main.ts",
        ],
    );
    assert.deepEqual(
        buildSshArgs({ ...base, destination: "user@example.invalid", port: 2222, identityFile: "/keys/id" }),
        [
            "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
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
    ]) {
        assert.throws(
            () => buildSshArgs(invalid),
            (error: unknown) => error instanceof ExecutorClientError && error.code === "InvalidContract",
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
    };
    assert.deepEqual(buildSshPreflightArgs(base), [
        "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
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
    };
    const echoScript = "const rl=require('readline').createInterface({input:process.stdin});"
        + "rl.on('line',l=>{const r=JSON.parse(l);process.stdout.write(JSON.stringify({id:r.id,ok:true,result:"
        + JSON.stringify(facts) + "})+'\\n')})";
    class FakeSshTransport extends SshExecutorTransport {
        spawnCount = 0;
        preflightCalls = 0;
        private readonly outcome: { code: number; stdout: string };
        constructor(options: SshExecutorOptions, outcome: { code: number; stdout: string }) {
            super(options);
            this.outcome = outcome;
        }
        protected override runPreflightCommand(_args: string[]): Promise<{ code: number; stdout: string }> {
            this.preflightCalls++;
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
    await assert.rejects(
        new ExecutorClient(mismatched).inspect("/work"),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "ExecutorIdentityMismatch",
    );
    assert.equal(mismatched.preflightCalls, 1, "failed preflight is sticky per transport");
    assert.equal(mismatched.spawnCount, 0);

    const refused = new FakeSshTransport(base, { code: 1, stdout: "" });
    await assert.rejects(
        new ExecutorClient(refused).inspect("/work"),
        (error: unknown) => error instanceof ExecutorClientError && error.code === "ExecutorIdentityMismatch",
    );
    assert.equal(refused.spawnCount, 0, "helper must not spawn after preflight failure");

    const ok = new FakeSshTransport(base, { code: 0, stdout: goodStdout });
    const client = new ExecutorClient(ok);
    const inspected = await client.inspect("/work");
    assert.deepEqual(inspected, facts);
    await client.inspect("/work");
    assert.equal(ok.preflightCalls, 1, "preflight runs exactly once per transport");
    assert.equal(ok.spawnCount, 1, "helper spawns once after successful preflight");
    await ok.close();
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

test("executor sessions keep one transport across prepare/run/status", async () => {
    let opened = 0;
    let closed = 0;
    const methods: string[] = [];
    const transport: ExecutorTransport = {
        request: async (line) => {
            const { id, method } = JSON.parse(line) as { id: string; method: string };
            methods.push(method);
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
    });
    assert.equal(result.profile.identity.hostId, facts.identity.hostId);
    assert.equal(result.profile.identity.bootId, facts.identity.bootId);
    assert.equal(result.sealed.version, "1");
    assert.deepEqual(loadSealedLinuxProfile(store, result.sealed), result.profile);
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
                    ? { status: "succeeded", exitCode: 0 }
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
                    ? { status: "succeeded", exitCode: 0 }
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
