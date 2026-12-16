import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createHash, generateKeyPairSync } from "node:crypto";
import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, parse } from "node:path";
import { test, type TestContext } from "node:test";
import { fileURLToPath } from "node:url";
import {
    buildHelperDistribution,
    createExecutorCapabilityRegistry,
    DistributionError,
    handleRequestLine,
    HelperError,
    installHelperDistribution,
    readExecutorManifest,
    signHelperDistribution,
    verifyHelperDistributionSignature,
    type ExecutorCapabilityRegistry,
    type ProcessRunner,
    type RegisteredExecutable,
    type SpawnOutcome,
    type SystemFactsProvider,
} from "../../../packages/linux-executor/src/index.ts";
import { acquireLock, loadRecord, saveRecord } from "../../../packages/linux-executor/src/storage.ts";

const repoRoot = fileURLToPath(new URL("../../../", import.meta.url));
const errorCatalogPath = join(repoRoot, "docs/e19/E19-A1-ERROR-SAMPLES.json");
const dependencyPlanDir = join(repoRoot, "docs/e19/dependency-plans");
const nodeRegistryPath = join(repoRoot, "docs/e19/E19-A1-NODE-REGISTRY.json");

const authority = {
    rootId: "root-e19a1",
    restoreGeneration: "gen-e19a1",
    authorityId: "authority-e19a1",
    authorityEpoch: "epoch-e19a1",
    fencingToken: "fence-e19a1",
};

const facts: SystemFactsProvider = {
    machineId: () => "machine-e19a1",
    bootId: () => "boot-e19a1",
    userId: () => "dev",
    distributionId: () => "ubuntu",
    statfs: () => ({ type: 1, bsize: 4096, bfree: 1024 }),
    probeCaseSensitive: () => true,
    symlinksSupported: () => true,
    unixModesSupported: () => true,
};

class FakeRegistry implements ExecutorCapabilityRegistry {
    readonly tool: RegisteredExecutable;
    tampered = false;

    constructor(path = "/bin/echo") {
        this.tool = { toolId: "echo", path, sha256: "0".repeat(64) };
    }

    resolve(executable: string): RegisteredExecutable {
        if (executable !== this.tool.path) {
            throw new HelperError("ExecutorUnsupported", `executable is not registered: ${executable}`);
        }
        return this.tool;
    }

    verify(): void {
        if (this.tampered) throw new HelperError("ExecutorIdentityMismatch", "registered executable digest mismatch");
    }
}

class VanishingRunner implements ProcessRunner {
    private nextPid = 9100;
    private readonly alive = new Set<number>();

    spawn(): { pid: number; pgid: number; exited: Promise<SpawnOutcome> } {
        const pid = this.nextPid++;
        this.alive.add(pid);
        return { pid, pgid: pid, exited: new Promise<SpawnOutcome>(() => {}) };
    }

    groupAlive(pgid: number): boolean {
        return this.alive.has(pgid);
    }

    terminateGroup(pgid: number): void {
        this.alive.delete(pgid);
    }

    vanish(pid: number): void {
        this.alive.delete(pid);
    }
}

function makeRoot(t: TestContext): string {
    const root = mkdtempSync(join(tmpdir(), "chipdeck-e19a1-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    return root;
}

function substituteRoot(value: unknown, root: string): unknown {
    if (typeof value === "string") return value.replaceAll("$REMOTE_ROOT", root);
    if (Array.isArray(value)) return value.map((item) => substituteRoot(item, root));
    if (value !== null && typeof value === "object") {
        return Object.fromEntries(Object.entries(value).map(([key, item]) => [key, substituteRoot(item, root)]));
    }
    return value;
}

type ErrorSample = {
    id: string;
    code: string;
    layer: string;
    trigger: { method: string; params: Record<string, unknown> };
    triggerSha256: string;
    rejectionStage: string;
    remoteProcessCreated: boolean | null;
    operationIdRetained: boolean;
    claimRetained: boolean;
    operationNote: string;
    nextStep: string;
    replay:
        | { kind: "helper"; setup: string; expect: { ok: boolean; errorCode?: string; status?: string } }
        | { kind: "blocked"; owner: string; blockedBy: string[] };
};

type ErrorCatalog = {
    schemaVersion: string;
    owner: string;
    protocolVersion: string;
    requiredCodes: string[];
    samples: ErrorSample[];
};

type DependencyPlan = {
    schemaVersion: string;
    planId: string;
    kind: string;
    status: string;
    blockedBy: string[];
    source: { identity: string; version: string | null; commit: string | null; digest: string | null };
    targetPath: string;
    permissions: string;
    networkScope: string;
    cache: { mode: string; digestRequired: boolean };
    capacityPrerequisites: string[];
    verificationCommand: string;
    failureRollback: string;
    review: { owner: string; reviewer: string | null };
    evidence: { basis: string[]; notProven: string[] };
};

function readErrorCatalog(): ErrorCatalog {
    return JSON.parse(readFileSync(errorCatalogPath, "utf8")) as ErrorCatalog;
}

async function replayHelperSample(sample: ErrorSample, root: string) {
    if (sample.replay.kind !== "helper") throw new Error("not a helper sample");
    const registry = new FakeRegistry(sample.replay.setup === "filesystem-preflight-unsupported"
        ? String(sample.trigger.params.executable)
        : "/bin/echo");
    const runner = new VanishingRunner();
    const params = substituteRoot(sample.trigger.params, root) as Record<string, unknown>;
    if (sample.replay.setup === "registry-tampered") registry.tampered = true;
    if (sample.replay.setup === "foreign-lock") {
        const remoteRunId = String(params.remoteRunId);
        mkdirSync(join(root, "locks"), { recursive: true });
        assert.equal(acquireLock(root, {
            remoteRunId,
            rootId: "foreign-root",
            authorityId: "foreign-authority",
            fencingToken: "foreign-fence",
            pid: process.pid,
            createdAt: "2026-12-12T00:00:00.000Z",
        }), true);
    }
    if (sample.replay.setup === "vanished-run") {
        // A helper restart leaves a running record whose process is gone and whose exit
        // event no longer exists; only then is "unknown" the honest observation.
        const remoteRunId = String(params.remoteRunId);
        mkdirSync(join(root, "state"), { recursive: true });
        saveRecord(root, {
            remoteRunId, status: "running", executable: "/bin/echo", args: [],
            toolId: "echo", toolSha256: "0".repeat(64), authority: { ...authority },
            pid: 9101, pgid: 9101, createdAt: "2026-12-12T00:00:00.000Z",
            startedAt: "2026-12-12T00:00:00.000Z",
        });
    }
    const deps = {
        facts, runner, registry,
        ...(sample.replay.setup === "filesystem-preflight-unsupported"
            ? { filesystemPreflight: () => { throw new HelperError("FilesystemSemanticsUnsupported", "test root lacks required semantics"); } }
            : {}),
    };
    const response = JSON.parse(await handleRequestLine(JSON.stringify({
        id: sample.id,
        method: sample.trigger.method,
        params,
    }), deps)) as {
        ok: boolean;
        result?: { status?: string };
        error?: { code: string; message: string };
    };
    if (sample.replay.setup === "filesystem-preflight-unsupported") {
        assert.equal(loadRecord(root, String(params.remoteRunId)), undefined);
    }
    return response;
}

test("engineering-E19 E19-A1 error catalog is complete and replayable", async (t) => {
    const catalog = readErrorCatalog();
    assert.equal(catalog.schemaVersion, "e19-a1.error-samples.v1");
    assert.equal(catalog.owner, "E19-A");
    assert.equal(catalog.protocolVersion, "1");
    assert.ok(catalog.samples.length >= catalog.requiredCodes.length);

    const ids = new Set<string>();
    for (const sample of catalog.samples) {
        assert.equal(ids.has(sample.id), false, `duplicate sample id ${sample.id}`);
        ids.add(sample.id);
        assert.match(sample.triggerSha256, /^[0-9a-f]{64}$/u, `${sample.id} trigger digest`);
        assert.equal(sample.triggerSha256, createHash("sha256").update(JSON.stringify(sample.trigger)).digest("hex"),
            `${sample.id} trigger digest does not match the frozen trigger`);
        assert.equal(typeof sample.trigger.method, "string");
        assert.equal(typeof sample.trigger.params, "object");
        assert.equal(sample.rejectionStage.length > 0, true, `${sample.id} rejection stage`);
        assert.equal(typeof sample.operationIdRetained, "boolean", `${sample.id} operation retention flag`);
        assert.equal(typeof sample.claimRetained, "boolean", `${sample.id} claim retention flag`);
        assert.equal(sample.operationNote.length > 0, true, `${sample.id} operation note`);
        assert.equal(sample.nextStep.length > 0, true, `${sample.id} next step`);
        assert.ok(sample.remoteProcessCreated === true || sample.remoteProcessCreated === false
            || sample.remoteProcessCreated === null, `${sample.id} process creation flag`);
        if (sample.replay.kind === "blocked") {
            assert.match(sample.replay.owner, /^[FSE]\d{2}(?:-[A-Za-z0-9]+)*$/u);
            assert.ok(sample.replay.blockedBy.length > 0, `${sample.id} blockedBy`);
        }
    }
    for (const code of catalog.requiredCodes) {
        assert.ok(catalog.samples.some((sample) => sample.code === code), `missing required error code ${code}`);
    }

    for (const sample of catalog.samples.filter((entry) => entry.replay.kind === "helper")) {
        const root = makeRoot(t);
        const response = await replayHelperSample(sample, root);
        if (sample.replay.kind !== "helper") continue;
        assert.equal(response.ok, sample.replay.expect.ok, `${sample.id} ok flag`);
        if (sample.replay.expect.ok) {
            assert.equal(response.result?.status, sample.replay.expect.status, `${sample.id} status`);
        } else {
            assert.equal(response.error?.code, sample.replay.expect.errorCode, `${sample.id} error code`);
        }
    }
});

type NodeRecord = {
    alias: string;
    sshAlias?: string;
    status: string;
    observedAt: string | null;
    identity: {
        pretty?: string;
        distro?: string;
        version?: string;
        hostname?: string;
        arch?: string;
        kernel?: string;
        libc?: string;
        machineIdSha256?: string;
        bootIdSha256?: string;
        hostId?: string;
        bootId?: string;
        hostIdConflictWith?: string;
        knownHostsFingerprint?: string;
        sshEd25519HostKeyFingerprint?: string;
        hostKeyOutOfBandVerified: boolean;
        tencentConsoleIdentityVerified?: boolean;
        tencentMetadataIsOutOfBandProof?: boolean;
        identityProbeExitCodes?: Record<string, number>;
    } | null;
    capacity: {
        memoryBytes?: number;
        diskFreeBytes?: number;
        nproc?: number;
        memoryKiB?: number;
        cpuCount?: number;
        rootFilesystem?: { sizeKiB: number; usedKiB: number; freeKiB: number; usePercent: number };
        observedAt?: string;
        probeStatus?: string;
        smallBuildReady?: boolean | null;
        fullYoctoReady?: boolean | null;
    } | null;
    tools: {
        versions?: Record<string, string>;
        missingOnPath?: string[];
        systemNodeOnPath?: boolean;
        pinnedNode?: { path: string; version: string; onPath: boolean };
        present?: Record<string, string>;
        missing?: string[];
        observedAt?: string;
        probeStatus?: string;
    } | null;
    cgroup: { filesystem: string; unifiedV2: boolean; controllers: string[] } | null;
    unverified: string[];
    blockedReasons: string[];
    consoleMetadata?: Record<string, string | number>;
    evidence: Record<string, string>;
};

type NodeRegistry = {
    schemaVersion: string;
    owner: string;
    recordedAt: string;
    nodes: NodeRecord[];
};

function spawnHelperPrepare(
    entry: string,
    manifestPath: string,
    remoteRoot: string,
    toolPath: string,
): Promise<{ ok: boolean; result?: { toolId?: string }; error?: { code?: string } }> {
    // The shared tsconfig targets ES2023, whose lib omits Promise.withResolvers.
    return new Promise((resolve, reject) => {
        const child = spawn(process.execPath, [entry], {
            env: { ...process.env, EMBIT_EXECUTOR_MANIFEST: manifestPath },
            stdio: ["pipe", "pipe", "pipe"],
            windowsHide: true,
        });
        let stdout = "";
        let stderr = "";
        child.stdout.setEncoding("utf8");
        child.stderr.setEncoding("utf8");
        child.stdout.on("data", (chunk: string) => { stdout += chunk; });
        child.stderr.on("data", (chunk: string) => { stderr += chunk; });
        child.once("error", reject);
        child.once("exit", (code) => {
            if (code !== 0) {
                reject(new Error(`helper exited with ${code}: ${stderr}`));
                return;
            }
            const line = stdout.split(/\r?\n/u).find((candidate) => candidate !== "");
            if (!line) {
                reject(new Error(`helper produced no response: ${stderr}`));
                return;
            }
            resolve(JSON.parse(line) as { ok: boolean; result?: { toolId?: string }; error?: { code?: string } });
        });
        child.stdin.write(`${JSON.stringify({
            id: "p1",
            method: "prepare",
            params: {
                remoteRoot,
                remoteRunId: "run-1",
                executable: toolPath,
                args: [],
                authority,
            },
        })}\n`);
        child.stdin.end();
    });
}

test("engineering-E19 E19-A1 fixed helper distribution installs and prepares", async (t) => {
    const root = makeRoot(t);
    const sourceRoot = join(repoRoot, "packages/linux-executor");
    const first = buildHelperDistribution({
        sourceRoot,
        outputRoot: join(root, "dist-a"),
        platform: "linux-x64",
        nodeVersion: "24.14.0",
    });
    const second = buildHelperDistribution({
        sourceRoot,
        outputRoot: join(root, "dist-b"),
        platform: "linux-x64",
        nodeVersion: "24.14.0",
    });
    assert.equal(first.files > 0, true);
    assert.equal(second.bundleDigest, first.bundleDigest, "rebuild must be deterministic");
    assert.equal(first.signaturePresent, false);

    const toolPath = join(root, "tool.sh");
    writeFileSync(toolPath, "#!/bin/sh\nexit 0\n", "utf8");
    const toolSha256 = createHash("sha256").update(readFileSync(toolPath)).digest("hex");
    const install = installHelperDistribution({
        distributionRoot: first.distributionRoot,
        targetRoot: join(root, "installed"),
        abi: "glibc-test",
        tools: [{ toolId: "tool", path: toolPath, sha256: toolSha256 }],
    });
    assert.equal(install.tools, 1);
    assert.equal(install.signaturePresent, false);
    assert.equal(install.signatureVerified, false);

    const manifest = readExecutorManifest(install.manifestPath);
    const registry = createExecutorCapabilityRegistry(manifest);
    registry.verify(registry.resolve(toolPath));

    const remoteRoot = join(root, "remote");
    mkdirSync(remoteRoot, { recursive: true });
    const response = await spawnHelperPrepare(install.entry, install.manifestPath, remoteRoot, toolPath);
    assert.equal(response.ok, true, JSON.stringify(response));
    assert.equal(response.result?.toolId, "tool");

    writeFileSync(toolPath, "#!/bin/sh\nexit 1\n", "utf8");
    assert.throws(
        () => registry.verify(registry.resolve(toolPath)),
        (error: unknown) => error instanceof HelperError && error.code === "ExecutorIdentityMismatch",
    );
});

test("engineering-E19 E19-A1 distribution rejects tampered bundles and busy targets", (t) => {
    const root = makeRoot(t);
    const sourceRoot = join(repoRoot, "packages/linux-executor");
    const distributionRoot = join(root, "dist");
    buildHelperDistribution({ sourceRoot, outputRoot: distributionRoot, platform: "linux-x64", nodeVersion: "24.14.0" });
    const entryPath = join(distributionRoot, "bundle", "src", "main.ts");
    writeFileSync(entryPath, `${readFileSync(entryPath, "utf8")}\n// tampered\n`, "utf8");
    assert.throws(
        () => installHelperDistribution({ distributionRoot, targetRoot: join(root, "tampered"), abi: "glibc-test" }),
        (error: unknown) => error instanceof DistributionError && error.code === "DistributionIntegrityFailed",
    );

    const validRoot = join(root, "dist-valid");
    buildHelperDistribution({ sourceRoot, outputRoot: validRoot, platform: "linux-x64", nodeVersion: "24.14.0" });
    const busyTarget = join(root, "busy");
    mkdirSync(busyTarget);
    writeFileSync(join(busyTarget, "keep.txt"), "keep", "utf8");
    assert.throws(
        () => installHelperDistribution({ distributionRoot: validRoot, targetRoot: busyTarget, abi: "glibc-test" }),
        (error: unknown) => error instanceof DistributionError && error.code === "DistributionTargetBusy",
    );
    assert.equal(readFileSync(join(busyTarget, "keep.txt"), "utf8"), "keep");
    assert.equal(existsSync(join(root, "tampered")), false);
});

test("engineering-E19 E19-A1 distribution accepts output and target roots on another drive", (t) => {
    // Windows relative() returns the absolute target across drives; the
    // outside-root check must not mistake that for a nested path (CI checks
    // out on one drive while TEMP lives on another). Build crosses from the
    // checkout drive to a writable root on another drive, and install crosses
    // back, so both checks run cross-drive in every environment. Skips only
    // when no second writable filesystem root exists.
    const sourceRoot = join(repoRoot, "packages/linux-executor");
    const sourceDrive = parse(repoRoot).root;
    let outputRoot: string | undefined;
    for (const letter of "ABCDEFGHIJKLMNOPQRSTUVWXYZ") {
        const candidate = `${letter}:\\`;
        if (candidate.toLowerCase() === sourceDrive.toLowerCase() || !existsSync(candidate)) continue;
        try {
            const probe = mkdtempSync(join(candidate, "chipdeck-xdrive-"));
            rmSync(probe, { recursive: true, force: true });
            outputRoot = `${probe}-dist`;
            break;
        } catch { /* unwritable root: try the next drive */ }
    }
    if (outputRoot === undefined) { t.skip("needs a second writable filesystem root"); return; }
    t.after(() => rmSync(outputRoot, { recursive: true, force: true }));
    buildHelperDistribution({ sourceRoot, outputRoot, platform: "linux-x64", nodeVersion: "24.14.0" });
    const targetBase = mkdtempSync(join(repoRoot, "chipdeck-xdrive-target-"));
    t.after(() => rmSync(targetBase, { recursive: true, force: true }));
    assert.notEqual(parse(outputRoot).root.toLowerCase(), parse(targetBase).root.toLowerCase());
    const receipt = installHelperDistribution({ distributionRoot: outputRoot, targetRoot: join(targetBase, "installed-xdrive"), abi: "glibc-test" });
    assert.equal(existsSync(receipt.manifestPath), true);
});

test("engineering-E19 E19-A1 signed distributions verify and tampering is rejected", (t) => {
    const root = makeRoot(t);
    const sourceRoot = join(repoRoot, "packages/linux-executor");
    const distribution = buildHelperDistribution({ sourceRoot, outputRoot: join(root, "dist") });
    const keys = generateKeyPairSync("ed25519");
    const privateKeyPath = join(root, "signing.pem");
    const publicKeyPath = join(root, "verify.pem");
    writeFileSync(privateKeyPath, keys.privateKey.export({ type: "pkcs8", format: "pem" }));
    writeFileSync(publicKeyPath, keys.publicKey.export({ type: "spki", format: "pem" }));

    assert.throws(
        () => verifyHelperDistributionSignature(distribution.distributionRoot, publicKeyPath),
        (error: unknown) => error instanceof DistributionError && error.code === "DistributionSignatureRequired",
    );
    const signed = signHelperDistribution({ distributionRoot: distribution.distributionRoot, privateKeyPath });
    assert.match(signed.signatureSha256, /^[0-9a-f]{64}$/u);
    verifyHelperDistributionSignature(distribution.distributionRoot, publicKeyPath);
    const installed = installHelperDistribution({
        distributionRoot: distribution.distributionRoot,
        targetRoot: join(root, "installed"),
        abi: "glibc-test",
        publicKeyPath,
    });
    assert.equal(installed.signaturePresent, true);
    assert.equal(installed.signatureVerified, true);

    const distributionPath = join(distribution.distributionRoot, "distribution.json");
    const raw = JSON.parse(readFileSync(distributionPath, "utf8")) as { signature: string };
    writeFileSync(distributionPath, JSON.stringify({
        ...raw,
        signature: Buffer.from("tampered").toString("base64"),
    }, null, 2) + "\n");
    assert.throws(
        () => verifyHelperDistributionSignature(distribution.distributionRoot, publicKeyPath),
        (error: unknown) => error instanceof DistributionError && error.code === "DistributionSignatureInvalid",
    );

    signHelperDistribution({ distributionRoot: distribution.distributionRoot, privateKeyPath });
    writeFileSync(join(distribution.distributionRoot, "bundle", "src", "main.ts"), "tampered\n", "utf8");
    assert.throws(
        () => installHelperDistribution({
            distributionRoot: distribution.distributionRoot,
            targetRoot: join(root, "tampered-install"),
            abi: "glibc-test",
            publicKeyPath,
        }),
        (error: unknown) => error instanceof DistributionError && error.code === "DistributionIntegrityFailed",
    );

    const unsigned = buildHelperDistribution({ sourceRoot, outputRoot: join(root, "dist-unsigned") });
    assert.throws(
        () => installHelperDistribution({
            distributionRoot: unsigned.distributionRoot,
            targetRoot: join(root, "unsigned-install"),
            abi: "glibc-test",
            publicKeyPath,
            requireSignature: true,
        }),
        (error: unknown) => error instanceof DistributionError && error.code === "DistributionSignatureRequired",
    );

    const otherKeys = generateKeyPairSync("ed25519");
    const otherPublicPath = join(root, "other.pem");
    writeFileSync(otherPublicPath, otherKeys.publicKey.export({ type: "spki", format: "pem" }));
    assert.throws(
        () => verifyHelperDistributionSignature(distribution.distributionRoot, otherPublicPath),
        (error: unknown) => error instanceof DistributionError && error.code === "DistributionSignatureInvalid",
    );
});

test("engineering-E19 E19-A1 node registry separates verified and blocked candidates", () => {
    const registry = JSON.parse(readFileSync(nodeRegistryPath, "utf8")) as NodeRegistry;
    assert.equal(registry.schemaVersion, "e19-a1.node-registry.v1");
    assert.equal(registry.owner, "E19-A");
    assert.match(registry.recordedAt, /^\d{4}-\d{2}-\d{2}T/u);
    const byAlias = new Map(registry.nodes.map((node) => [node.alias, node]));
    assert.deepEqual([...byAlias.keys()].sort(), ["jdcloud", "lima", "tencent-hermes", "us"]);

    for (const alias of ["jdcloud", "us", "lima"]) {
        const node = byAlias.get(alias);
        assert.ok(node, alias);
        assert.equal(node.status, "read-only-verified", alias);
        assert.match(node.observedAt ?? "", /^\d{4}-\d{2}-\d{2}T/u, alias);
        assert.ok(node.identity, `${alias} identity`);
        assert.equal(node.identity.arch, "x86_64", alias);
        assert.equal(node.identity.hostKeyOutOfBandVerified, false, `${alias} must not claim out-of-band host-key verification`);
        assert.match(node.identity.knownHostsFingerprint ?? "", /^SHA256:/u, alias);
        assert.ok(node.capacity, `${alias} capacity`);
        assert.ok((node.capacity.memoryBytes ?? 0) > 0, alias);
        assert.ok((node.capacity.diskFreeBytes ?? 0) > 0, alias);
        assert.ok((node.capacity.nproc ?? 0) > 0, alias);
        assert.equal(node.capacity.fullYoctoReady, false, `${alias} full-Yocto precheck`);
        assert.ok(node.tools, `${alias} tools`);
        assert.equal(node.tools.pinnedNode?.version, "24.14.0", alias);
        assert.equal(node.tools.pinnedNode?.onPath, false, alias);
        assert.ok(node.unverified.includes("host key out-of-band verification"), alias);
        assert.ok(node.unverified.includes("network isolation"), alias);
        assert.ok(node.blockedReasons.length > 0, alias);
        assert.match(node.evidence.probe, new RegExp(`${alias}\\.json$`, "u"));
        assert.match(node.evidence.identity, new RegExp(`${alias}\\.identity\\.txt$`, "u"));
    }

    const jdcloud = byAlias.get("jdcloud");
    const us = byAlias.get("us");
    const lima = byAlias.get("lima");
    assert.ok(jdcloud && us && lima);
    assert.equal(jdcloud.capacity?.smallBuildReady, true);
    assert.equal(us.capacity?.smallBuildReady, false);
    assert.equal(lima.capacity?.smallBuildReady, false);
    assert.equal(jdcloud.tools?.systemNodeOnPath, true);
    assert.equal(us.tools?.systemNodeOnPath, true);
    assert.equal(lima.tools?.systemNodeOnPath, false);
    assert.ok(lima.tools?.missingOnPath);
    assert.ok(lima.tools.missingOnPath.includes("node"));
    assert.ok(lima.tools.missingOnPath.includes("npm"));
    assert.equal(jdcloud.cgroup?.unifiedV2, true);
    assert.equal(us.cgroup?.unifiedV2, true);
    assert.equal(lima.cgroup?.unifiedV2, false);

    const tencent = byAlias.get("tencent-hermes");
    assert.ok(tencent);
    assert.equal(tencent.status, "identity-conflict-blocked");
    assert.equal(tencent.sshAlias, "hermes");
    assert.equal(tencent.observedAt, "2026-12-14T14:42:41Z");
    assert.ok(tencent.identity);
    assert.equal(tencent.identity.hostname, "VM-0-15-ubuntu");
    assert.equal(tencent.identity.arch, "x86_64");
    assert.equal(tencent.identity.hostIdConflictWith, "us");
    assert.equal(tencent.identity.machineIdSha256, byAlias.get("us")?.identity?.machineIdSha256);
    assert.notEqual(
        tencent.identity.sshEd25519HostKeyFingerprint,
        byAlias.get("us")?.identity?.knownHostsFingerprint,
    );
    assert.match(tencent.identity.sshEd25519HostKeyFingerprint ?? "", /^SHA256:/u);
    assert.equal(tencent.identity.hostKeyOutOfBandVerified, false);
    assert.equal(tencent.identity.tencentConsoleIdentityVerified, false);
    assert.equal(tencent.identity.tencentMetadataIsOutOfBandProof, false);
    assert.deepEqual(tencent.identity.identityProbeExitCodes, { hostname: 0, machineIdDigest: 0, sshEd25519HostFingerprint: 0 });
    assert.ok(tencent.capacity);
    assert.equal(tencent.capacity.memoryKiB, 2014872);
    assert.equal(tencent.capacity.cpuCount, 2);
    assert.equal(tencent.capacity.rootFilesystem?.freeKiB, 35930244);
    assert.equal(tencent.capacity.probeStatus, "partial-observed-aggregate-exit-1");
    assert.equal(tencent.capacity.smallBuildReady, null);
    assert.ok(tencent.tools);
    assert.equal(tencent.tools.present?.node, "22.23.5");
    assert.equal(tencent.tools.present?.npm, "10.9.9");
    assert.ok(tencent.tools.missing?.includes("cmake"));
    assert.ok(tencent.tools.missing?.includes("kicad-cli"));
    assert.equal(tencent.tools.probeStatus, "partial-observed-aggregate-exit-1");
    assert.ok(tencent.blockedReasons.length > 0);
    assert.ok(tencent.blockedReasons.some((reason) => reason.includes("aggregate inventory wrapper exited 1")));
    assert.ok(tencent.unverified.includes("SSH host-key out-of-band verification"));
    assert.ok(tencent.unverified.includes("machine-id/hostId conflict with us remains unresolved"));
    assert.equal(tencent.consoleMetadata?.os, "Ubuntu Server 24.04 LTS 64-bit");

    const serialized = JSON.stringify(registry);
    assert.equal(/PRIVATE KEY|password=|ssh:\/\//iu.test(serialized), false, "registry must not contain secrets or endpoints");
});

test("engineering-E19 E19-A1 dependency plans freeze required fields and blockers", () => {
    const files = readdirSync(dependencyPlanDir).filter((file) => file.endsWith(".json")).sort();
    assert.equal(files.length, 4, "expected four independent DependencyPlans");
    const kinds = new Set<string>();
    for (const file of files) {
        const plan = JSON.parse(readFileSync(join(dependencyPlanDir, file), "utf8")) as DependencyPlan;
        assert.equal(plan.schemaVersion, "e19-a1.dependency-plan.v1", file);
        assert.match(plan.planId, /^E19-A1-DP-0[1-4]-[A-Z0-9]+$/u, file);
        assert.equal(plan.status, "blocked", `${file} must stay blocked until prerequisites and review exist`);
        assert.ok(plan.blockedBy.length > 0, `${file} blockedBy`);
        assert.equal(plan.source.identity.length > 0, true, `${file} source identity`);
        assert.equal(plan.source.version === null || typeof plan.source.version === "string", true, file);
        assert.equal(plan.source.commit === null || typeof plan.source.commit === "string", true, file);
        assert.equal(plan.source.digest === null || /^[0-9a-f]{64}$/u.test(plan.source.digest), true, file);
        assert.equal(plan.targetPath.length > 0, true, `${file} target path`);
        assert.equal(plan.permissions.length > 0, true, `${file} permissions`);
        assert.equal(plan.networkScope.length > 0, true, `${file} network scope`);
        assert.equal(plan.cache.mode.length > 0, true, `${file} cache mode`);
        assert.ok(plan.cache.digestRequired === true, `${file} cache digest requirement`);
        assert.ok(plan.capacityPrerequisites.length > 0, `${file} capacity prerequisites`);
        assert.equal(plan.verificationCommand.length > 0, true, `${file} verification command`);
        assert.equal(plan.failureRollback.length > 0, true, `${file} failure/rollback semantics`);
        assert.equal(plan.review.owner, "E19-A", `${file} review owner`);
        assert.equal(plan.review.reviewer, null, `${file} must not claim an independent review`);
        assert.ok(plan.evidence.basis.length > 0, `${file} evidence basis`);
        assert.ok(plan.evidence.notProven.length > 0, `${file} notProven evidence`);
        kinds.add(plan.kind);
    }
    assert.deepEqual([...kinds].sort(), [
        "helper-runtime-install",
        "source-tool-download",
        "system-packages-privilege",
        "wsl2-distribution-create",
    ]);
});
