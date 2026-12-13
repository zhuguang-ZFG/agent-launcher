import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test, type TestContext } from "node:test";
import { acquireLock, saveRecord } from "../../../packages/linux-executor/src/storage.ts";
import {
    cancelRun,
    assertFilesystemSemantics,
    createExecutorCapabilityRegistry,
    getRunStatus,
    handleRequestLine,
    HelperError,
    MAX_READ_ARTIFACT_BYTES,
    prepareRun,
    readExecutorManifest,
    readRunArtifact,
    startRun,
    type ExecutorCapabilityRegistry,
    type PrepareParams,
    type ProcessRunner,
    type RegisteredExecutable,
    type RunAuthority,
    type SpawnOutcome,
    type SpawnSpec,
    type SystemFactsProvider,
} from "../../../packages/linux-executor/src/index.ts";

const authority: RunAuthority = {
    rootId: "root-1",
    restoreGeneration: "gen-1",
    authorityId: "authority-1",
    authorityEpoch: "epoch-1",
    fencingToken: "token-1",
};

const echoParams: PrepareParams = {
    remoteRunId: "run-1",
    executable: "/bin/echo",
    args: ["hello"],
    authority,
};

class FakeRegistry implements ExecutorCapabilityRegistry {
    readonly allowed: Record<string, RegisteredExecutable> = {
        "/bin/echo": { toolId: "echo", path: "/bin/echo", sha256: "0".repeat(64) },
    };
    readonly verified: string[] = [];
    tampered = false;

    resolve(executable: string): RegisteredExecutable {
        const tool = this.allowed[executable];
        if (!tool) throw new HelperError("ExecutorUnsupported", `executable is not registered: ${executable}`);
        return tool;
    }

    verify(tool: RegisteredExecutable): void {
        this.verified.push(tool.toolId);
        if (this.tampered) throw new HelperError("ExecutorIdentityMismatch", "registered executable digest mismatch");
    }
}

class FakeRunner implements ProcessRunner {
    readonly spawned: SpawnSpec[] = [];
    readonly terminated: Array<{ pgid: number; signal: string }> = [];
    ignoreSigterm = false;
    deferSigtermKill = false;
    private nextPid = 4242;
    private readonly alive = new Set<number>();
    private readonly resolvers = new Map<number, (outcome: SpawnOutcome) => void>();

    spawn(spec: SpawnSpec) {
        this.spawned.push(spec);
        writeFileSync(spec.stdoutPath, "fake-output\n", "utf8");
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
        this.terminated.push({ pgid, signal });
        if (signal === "SIGTERM" && this.ignoreSigterm) return;
        if (signal === "SIGTERM" && this.deferSigtermKill) {
            setImmediate(() => this.kill(pgid, signal));
            return;
        }
        this.kill(pgid, signal);
    }

    finish(pid: number, exitCode: number): void {
        this.kill(pid, null, exitCode);
    }

    vanish(pid: number): void {
        this.alive.delete(pid);
    }

    deliverExit(pid: number, exitCode: number | null, signal: string | null = null): void {
        this.resolvers.get(pid)?.({ exitCode, signal });
    }

    private kill(pid: number, signal: string | null, exitCode: number | null = null): void {
        if (!this.alive.delete(pid)) return;
        this.resolvers.get(pid)?.({ exitCode, signal });
    }
}

function makeRoot(t: TestContext): string {
    const root = mkdtempSync(join(tmpdir(), "chipdeck-executor-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    return root;
}

function makeDeps(
    runner: ProcessRunner,
    sleep?: (milliseconds: number) => Promise<void>,
    registry: ExecutorCapabilityRegistry = new FakeRegistry(),
) {
    return {
        runner,
        registry,
        clock: () => new Date("2026-12-12T00:00:00.000Z"),
        ...(sleep ? { sleep } : {}),
    };
}

async function flush(): Promise<void> {
    await new Promise((resolve) => setImmediate(resolve));
    await new Promise((resolve) => setImmediate(resolve));
}

function hasCode(code: string): (error: unknown) => boolean {
    return (error: unknown) => error instanceof HelperError && error.code === code;
}

test("prepare is replayable for identical parameters and conflicts on change", (t) => {
    const root = makeRoot(t);
    const deps = makeDeps(new FakeRunner());
    const first = prepareRun(root, echoParams, deps);
    assert.equal(first.status, "prepared");
    assert.equal(first.createdAt, "2026-12-12T00:00:00.000Z");
    assert.equal(existsSync(join(root, "runs", "run-1", "work")), true);
    assert.equal(existsSync(join(root, "locks", "run-1.lock")), true);

    const replay = prepareRun(root, echoParams, deps);
    assert.equal(replay.createdAt, first.createdAt);

    assert.throws(
        () => prepareRun(root, { ...echoParams, args: ["other"] }, deps),
        hasCode("RunConflict"),
    );
    assert.throws(
        () => prepareRun(root, { ...echoParams, remoteRunId: "../escape" }, deps),
        hasCode("InvalidRun"),
    );
    assert.throws(
        () => prepareRun(root, { ...echoParams, remoteRunId: "run-2", executable: "echo" }, deps),
        hasCode("InvalidRun"),
    );
});

test("run records exit outcome and releases the lock", async (t) => {
    const root = makeRoot(t);
    const runner = new FakeRunner();
    const deps = makeDeps(runner);
    prepareRun(root, echoParams, deps);
    const running = startRun(root, "run-1", deps);
    assert.equal(running.status, "running");
    assert.equal(running.pid, 4242);
    assert.equal(runner.spawned.length, 1);
    assert.match(runner.spawned[0].cwd, /runs[/\\]run-1[/\\]work$/u);
    assert.match(runner.spawned[0].stdoutPath, /logs[/\\]stdout\.log$/u);

    runner.finish(4242, 0);
    await flush();
    const done = getRunStatus(root, "run-1", deps);
    assert.equal(done.status, "succeeded");
    assert.equal(done.exitCode, 0);
    assert.equal(existsSync(join(root, "locks", "run-1.lock")), false);
    assert.equal(readFileSync(join(root, "runs", "run-1", "logs", "stdout.log"), "utf8"), "fake-output\n");
    assert.throws(() => startRun(root, "run-1", deps), hasCode("RunConflict"));
});

test("status reports unknown when a restarted helper no longer tracks the run", (t) => {
    const root = makeRoot(t);
    const runner = new FakeRunner();
    const deps = makeDeps(runner);
    prepareRun(root, echoParams, deps);
    // Persist a running record with a dead group as a previous helper would have;
    // this process never spawned it, so it cannot settle the exit and must report unknown.
    saveRecord(root, {
        remoteRunId: "run-1", status: "running", executable: echoParams.executable,
        args: [...echoParams.args], toolId: "echo", toolSha256: "0".repeat(64),
        authority: { ...authority }, pid: 4242, pgid: 4242,
        createdAt: "2026-12-12T00:00:00.000Z", startedAt: "2026-12-12T00:00:00.000Z",
    });
    assert.equal(getRunStatus(root, "run-1", deps).status, "unknown");
    assert.throws(() => getRunStatus(root, "missing", deps), hasCode("RunNotFound"));
});

test("cancel escalates SIGTERM to SIGKILL and is idempotent on terminal runs", async (t) => {
    const root = makeRoot(t);
    const runner = new FakeRunner();
    runner.ignoreSigterm = true;
    const deps = makeDeps(runner, async () => {});
    prepareRun(root, echoParams, deps);
    startRun(root, "run-1", deps);
    const cancelled = await cancelRun(root, "run-1", deps, 200);
    assert.equal(cancelled.status, "cancelled");
    assert.deepEqual(runner.terminated.map((entry) => entry.signal), ["SIGTERM", "SIGKILL"]);
    await flush();
    assert.equal(getRunStatus(root, "run-1", deps).status, "cancelled");

    const again = await cancelRun(root, "run-1", deps, 200);
    assert.equal(again.status, "cancelled");
    assert.equal(runner.terminated.length, 2);
});

test("cancel wins over the exit handler when termination lands during grace polling", async (t) => {
    const root = makeRoot(t);
    const runner = new FakeRunner();
    runner.deferSigtermKill = true;
    const deps = makeDeps(runner, async () => { await flush(); });
    prepareRun(root, echoParams, deps);
    startRun(root, "run-1", deps);
    const cancelled = await cancelRun(root, "run-1", deps, 2000);
    assert.equal(cancelled.status, "cancelled");
    assert.deepEqual(runner.terminated.map((entry) => entry.signal), ["SIGTERM"]);
    await flush();
    assert.equal(getRunStatus(root, "run-1", deps).status, "cancelled");
});

test("cancel of a prepared run never spawns", async (t) => {
    const root = makeRoot(t);
    const runner = new FakeRunner();
    const deps = makeDeps(runner, async () => {});
    prepareRun(root, echoParams, deps);
    const cancelled = await cancelRun(root, "run-1", deps);
    assert.equal(cancelled.status, "cancelled");
    assert.equal(runner.spawned.length, 0);
});

test("protocol dispatch drives prepare/run/status/cancel end to end", async (t) => {
    const root = makeRoot(t);
    const runner = new FakeRunner();
    const facts: SystemFactsProvider = {
        machineId: () => "machine-1",
        bootId: () => "boot-1",
        userId: () => "dev",
        distributionId: () => "ubuntu",
        statfs: () => ({ type: 1, bsize: 4096, bfree: 10 }),
        probeCaseSensitive: () => true,
        symlinksSupported: () => true,
        unixModesSupported: () => true,
    };
    const deps = {
        facts, runner, registry: new FakeRegistry(),
        clock: () => new Date("2026-12-12T00:00:00.000Z"), sleep: async () => {},
    };
    const call = async (id: string, method: string, params: unknown) =>
        JSON.parse(await handleRequestLine(JSON.stringify({ id, method, params }), deps)) as {
            id: string; ok: boolean; result?: { status?: string }; error?: { code: string };
        };

    const prepared = await call("p1", "prepare", { remoteRoot: root, ...echoParams });
    assert.equal(prepared.ok, true);
    assert.equal(prepared.result?.status, "prepared");

    const badPrepare = await call("p2", "prepare", { remoteRoot: root, remoteRunId: "run-2" });
    assert.equal(badPrepare.ok, false);
    assert.equal(badPrepare.error?.code, "InvalidRequest");

    const started = await call("r1", "run", { remoteRoot: root, remoteRunId: "run-1" });
    assert.equal(started.result?.status, "running");

    const cancelled = await call("c1", "cancel", { remoteRoot: root, remoteRunId: "run-1", timeoutMs: 200 });
    assert.equal(cancelled.result?.status, "cancelled");

    const missing = await call("s1", "status", { remoteRoot: root, remoteRunId: "missing" });
    assert.equal(missing.ok, false);
    assert.equal(missing.error?.code, "RunNotFound");
});

test("readArtifact returns contained output with digest and size", (t) => {
    const root = makeRoot(t);
    const deps = makeDeps(new FakeRunner());
    prepareRun(root, echoParams, deps);
    const outputDir = join(root, "runs", "run-1", "output");
    mkdirSync(join(outputDir, "sub"), { recursive: true });
    writeFileSync(join(outputDir, "report.txt"), "hello-artifact", "utf8");
    writeFileSync(join(outputDir, "sub", "deep.txt"), "deep", "utf8");
    const report = readRunArtifact(root, "run-1", "report.txt");
    assert.equal(report.path, "report.txt");
    assert.equal(report.size, 14);
    assert.equal(Buffer.from(report.contentBase64, "base64").toString("utf8"), "hello-artifact");
    assert.equal(report.sha256, createHash("sha256").update("hello-artifact").digest("hex"));
    assert.equal(readRunArtifact(root, "run-1", "sub/deep.txt").size, 4);
});

test("readArtifact rejects escapes, missing files, unknown runs and oversized files", (t) => {
    const root = makeRoot(t);
    const deps = makeDeps(new FakeRunner());
    prepareRun(root, echoParams, deps);
    const outputDir = join(root, "runs", "run-1", "output");
    writeFileSync(join(outputDir, "report.txt"), "x", "utf8");
    assert.throws(() => readRunArtifact(root, "run-1", "../state/run-1.json"), hasCode("InvalidRun"));
    assert.throws(() => readRunArtifact(root, "run-1", "/etc/passwd"), hasCode("InvalidRun"));
    assert.throws(() => readRunArtifact(root, "run-1", "missing.txt"), hasCode("ArtifactNotFound"));
    assert.throws(() => readRunArtifact(root, "missing-run", "report.txt"), hasCode("RunNotFound"));
    writeFileSync(join(outputDir, "big.bin"), Buffer.alloc(MAX_READ_ARTIFACT_BYTES + 1, 1));
    assert.throws(() => readRunArtifact(root, "run-1", "big.bin"), hasCode("ArtifactTooLarge"));
    const outside = join(root, "outside.txt");
    writeFileSync(outside, "secret", "utf8");
    let linked = false;
    try {
        symlinkSync(outside, join(outputDir, "escape.txt"));
        linked = true;
    } catch {
        linked = false;
    }
    if (!linked) {
        t.skip("symlinks unavailable on this host");
        return;
    }
    assert.throws(() => readRunArtifact(root, "run-1", "escape.txt"), hasCode("InvalidRun"));
});

function sha256File(path: string): string {
    return createHash("sha256").update(readFileSync(path)).digest("hex");
}

interface ManifestFixture {
    root: string;
    manifestPath: string;
    entryPath: string;
    toolPath: string;
}

function writeExecutorManifest(t: TestContext): ManifestFixture {
    const root = makeRoot(t);
    const installRoot = join(root, "helper");
    mkdirSync(installRoot, { recursive: true });
    const entryPath = join(installRoot, "main.mjs");
    writeFileSync(entryPath, "console.log('helper');\n", "utf8");
    const toolPath = join(root, "tool.sh");
    writeFileSync(toolPath, "#!/bin/sh\nexit 0\n", "utf8");
    const manifest = {
        schemaVersion: 1,
        helper: {
            version: "0.1.0-test",
            platform: "linux-x64",
            abi: "glibc-test",
            installRoot,
            entry: entryPath,
            sha256: sha256File(entryPath),
        },
        tools: [{ toolId: "tool", path: toolPath, sha256: sha256File(toolPath) }],
    };
    const manifestPath = join(root, "executor-manifest.json");
    writeFileSync(manifestPath, JSON.stringify(manifest), "utf8");
    return { root, manifestPath, entryPath, toolPath };
}

test("startup manifest binds execution to registered tool paths and digests", (t) => {
    const fixture = writeExecutorManifest(t);
    const manifest = readExecutorManifest(fixture.manifestPath);
    assert.equal(manifest.tools[0].toolId, "tool");
    const registry = createExecutorCapabilityRegistry(manifest);
    const tool = registry.resolve(fixture.toolPath);
    assert.equal(tool.toolId, "tool");
    registry.verify(tool);

    const outsider = join(fixture.root, "outsider.sh");
    writeFileSync(outsider, "#!/bin/sh\nexit 0\n", "utf8");
    assert.throws(() => registry.resolve(outsider), hasCode("ExecutorUnsupported"));
    assert.throws(() => registry.resolve("tool.sh"), hasCode("ExecutorUnsupported"));

    writeFileSync(fixture.toolPath, "#!/bin/sh\nexit 1\n# changed bytes\n", "utf8");
    assert.throws(() => registry.verify(tool), hasCode("ExecutorIdentityMismatch"));
});

test("manifest validation rejects malformed or hollow registrations", (t) => {
    const fixture = writeExecutorManifest(t);
    type RawManifest = {
        schemaVersion: number;
        helper: { version: string; platform: string; abi: string; installRoot: string; entry: string; sha256: string };
        tools: Array<{ toolId: string; path: string; sha256: string }>;
    };
    const raw = JSON.parse(readFileSync(fixture.manifestPath, "utf8")) as RawManifest;
    const write = (value: RawManifest) => writeFileSync(fixture.manifestPath, JSON.stringify(value), "utf8");

    write({ ...raw, tools: [] });
    const inspectOnly = readExecutorManifest(fixture.manifestPath);
    const inspectOnlyRegistry = createExecutorCapabilityRegistry(inspectOnly);
    assert.throws(() => inspectOnlyRegistry.resolve(fixture.toolPath), hasCode("ExecutorUnsupported"));

    write({ ...raw, tools: [{ ...raw.tools[0], path: "relative/tool.sh" }] });
    assert.throws(() => readExecutorManifest(fixture.manifestPath), hasCode("ManifestInvalid"));

    write({ ...raw, tools: [{ ...raw.tools[0], sha256: "not-a-digest" }] });
    assert.throws(() => readExecutorManifest(fixture.manifestPath), hasCode("ManifestInvalid"));

    write({ ...raw, tools: [raw.tools[0], { ...raw.tools[0], toolId: "tool-2" }] });
    assert.throws(() => readExecutorManifest(fixture.manifestPath), hasCode("ManifestInvalid"));

    write(raw);
    writeFileSync(fixture.entryPath, "tampered\n", "utf8");
    assert.throws(() => readExecutorManifest(fixture.manifestPath), hasCode("ExecutorIdentityMismatch"));
});

test("prepare rejects an executable outside the capability registry", (t) => {
    const root = makeRoot(t);
    const deps = makeDeps(new FakeRunner());
    assert.throws(
        () => prepareRun(root, { ...echoParams, remoteRunId: "run-2", executable: "/bin/sh" }, deps),
        hasCode("ExecutorUnsupported"),
    );
    assert.throws(
        () => prepareRun(root, { ...echoParams, remoteRunId: "run-3", args: ["ok", "bad\0arg"] }, deps),
        hasCode("InvalidRun"),
    );
    assert.equal(existsSync(join(root, "runs", "run-2")), false);
});

test("prepare reports ResourceBusy when another live authority holds the run lock", (t) => {
    const root = makeRoot(t);
    const deps = makeDeps(new FakeRunner());
    mkdirSync(join(root, "locks"), { recursive: true });
    assert.equal(acquireLock(root, {
        remoteRunId: "run-1",
        rootId: "other-root",
        authorityId: "other-authority",
        fencingToken: "other-fence",
        pid: process.pid,
        createdAt: "2026-12-12T00:00:00.000Z",
    }), true);
    assert.throws(() => prepareRun(root, echoParams, deps), hasCode("ResourceBusy"));
});

test("run re-verifies the prepared tool before spawning", (t) => {
    const root = makeRoot(t);
    const runner = new FakeRunner();
    const registry = new FakeRegistry();
    const deps = makeDeps(runner, undefined, registry);
    const prepared = prepareRun(root, echoParams, deps);
    assert.equal(prepared.toolId, "echo");
    assert.equal(prepared.toolSha256, "0".repeat(64));
    assert.deepEqual(registry.verified, ["echo"]);

    registry.tampered = true;
    assert.throws(() => startRun(root, "run-1", deps), hasCode("ExecutorIdentityMismatch"));
    assert.equal(runner.spawned.length, 0);
    const failed = getRunStatus(root, "run-1", deps);
    assert.equal(failed.status, "failed");
    assert.equal(failed.error, "ExecutorIdentityMismatch");
    assert.equal(existsSync(join(root, "locks", "run-1.lock")), false);
});

test("protocol refuses execution when no capability manifest is loaded", async () => {
    const facts: SystemFactsProvider = {
        machineId: () => "machine-1",
        bootId: () => "boot-1",
        userId: () => "dev",
        distributionId: () => "ubuntu",
        statfs: () => ({ type: 1, bsize: 4096, bfree: 10 }),
        probeCaseSensitive: () => true,
        symlinksSupported: () => true,
        unixModesSupported: () => true,
    };
    const response = JSON.parse(await handleRequestLine(JSON.stringify({
        id: "p1", method: "prepare", params: { remoteRoot: "/work", ...echoParams },
    }), { facts, runner: new FakeRunner() })) as { ok: boolean; error?: { code: string } };
    assert.equal(response.ok, false);
    assert.equal(response.error?.code, "ExecutorUnsupported");
});

test("protocol dispatch serves readArtifact and validates its params", async (t) => {
    const root = makeRoot(t);
    const runner = new FakeRunner();
    const facts: SystemFactsProvider = {
        machineId: () => "machine-1",
        bootId: () => "boot-1",
        userId: () => "dev",
        distributionId: () => "ubuntu",
        statfs: () => ({ type: 1, bsize: 4096, bfree: 10 }),
        probeCaseSensitive: () => true,
        symlinksSupported: () => true,
        unixModesSupported: () => true,
    };
    const deps = { facts, runner, clock: () => new Date("2026-12-12T00:00:00.000Z"), sleep: async () => {} };
    prepareRun(root, echoParams, { runner, registry: new FakeRegistry(), clock: deps.clock });
    writeFileSync(join(root, "runs", "run-1", "output", "report.txt"), "via-protocol", "utf8");
    const call = async (id: string, method: string, params: unknown) =>
        JSON.parse(await handleRequestLine(JSON.stringify({ id, method, params }), deps)) as {
            id: string; ok: boolean; result?: { contentBase64?: string }; error?: { code: string };
        };
    const ok = await call("a1", "readArtifact", { remoteRoot: root, remoteRunId: "run-1", path: "report.txt" });
    assert.equal(ok.ok, true);
    assert.equal(Buffer.from(ok.result?.contentBase64 ?? "", "base64").toString("utf8"), "via-protocol");
    const missing = await call("a2", "readArtifact", { remoteRoot: root, remoteRunId: "run-1" });
    assert.equal(missing.ok, false);
    assert.equal(missing.error?.code, "InvalidRequest");
    const escape = await call("a3", "readArtifact", { remoteRoot: root, remoteRunId: "run-1", path: "../state/run-1.json" });
    assert.equal(escape.ok, false);
    assert.equal(escape.error?.code, "InvalidRun");
});

test("prepare rejects unsupported filesystem semantics before creating run state", async (t) => {
    const root = makeRoot(t);
    const base: SystemFactsProvider = {
        machineId: () => "machine-1",
        bootId: () => "boot-1",
        userId: () => "dev",
        distributionId: () => "ubuntu",
        statfs: () => ({ type: 1, bsize: 4096, bfree: 10 }),
        probeCaseSensitive: () => true,
        symlinksSupported: () => true,
        unixModesSupported: () => true,
    };
    const cases: Array<[string, Partial<SystemFactsProvider>]> = [
        ["case-insensitive", { probeCaseSensitive: () => false }],
        ["no-symlinks", { symlinksSupported: () => false }],
        ["no-unix-modes", { unixModesSupported: () => false }],
        ["probe-failure", { probeCaseSensitive: () => { throw new Error("probe failed"); } }],
    ];
    for (const [label, override] of cases) {
        const facts: SystemFactsProvider = { ...base, ...override };
        const response = JSON.parse(await handleRequestLine(JSON.stringify({
            id: label,
            method: "prepare",
            params: { remoteRoot: root, ...echoParams },
        }), {
            facts, runner: new FakeRunner(), registry: new FakeRegistry(),
            filesystemPreflight: (remoteRoot) => assertFilesystemSemantics(facts, remoteRoot),
        })) as {
            ok: boolean;
            error?: { code: string };
        };
        assert.equal(response.ok, false, label);
        assert.equal(response.error?.code, "FilesystemSemanticsUnsupported", label);
        assert.equal(existsSync(join(root, "runs")), false, `${label} created run state`);
    }
});

test("prepare creates a missing remote root before probing semantics", async (t) => {
    const root = makeRoot(t);
    const remoteRoot = join(root, "new-remote");
    const facts: SystemFactsProvider = {
        machineId: () => "machine-1",
        bootId: () => "boot-1",
        userId: () => "dev",
        distributionId: () => "ubuntu",
        statfs: () => ({ type: 1, bsize: 4096, bfree: 10 }),
        probeCaseSensitive: () => true,
        symlinksSupported: () => true,
        unixModesSupported: () => true,
    };
    const response = JSON.parse(await handleRequestLine(JSON.stringify({
        id: "new-root",
        method: "prepare",
        params: { remoteRoot, ...echoParams },
    }), {
        facts, runner: new FakeRunner(), registry: new FakeRegistry(),
        filesystemPreflight: (target) => assertFilesystemSemantics(facts, target),
    })) as { ok: boolean };
    assert.equal(response.ok, true);
    assert.equal(existsSync(join(remoteRoot, "runs", "run-1")), true);
});

test("status keeps running while this helper still tracks the exited child", async (t) => {
    const root = makeRoot(t);
    const runner = new FakeRunner();
    const deps = makeDeps(runner);
    prepareRun(root, echoParams, deps);
    const started = startRun(root, "run-1", deps);
    assert.equal(started.status, "running");
    const pgid = started.pgid as number;
    // The OS process group is gone before the exit event is delivered: the run is
    // still owned by this helper, so status must not guess "unknown".
    runner.vanish(pgid);
    assert.equal(getRunStatus(root, "run-1", deps).status, "running");
    runner.deliverExit(pgid, 0);
    await flush();
    const settled = getRunStatus(root, "run-1", deps);
    assert.equal(settled.status, "succeeded");
    assert.equal(settled.exitCode, 0);
});
