// E17 parse worker: structured rejection instead of worker crashes, with a
// controlled file-in/JSON-out entry the Host can later spawn as a sidecar.
import assert from "node:assert/strict";
import { spawn, spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { existsSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import test, { type TestContext } from "node:test";
import { maxParseWorkerBase64Chars, runParseWorker }
    from "../../../packages/embedded-tools/src/hardware-context/parse-worker.ts";
import type { ParseWorkerAuthority } from "../../../packages/embedded-tools/src/hardware-context/parse-worker.ts";
import { FileHardwareSourceStore } from "../../../packages/embedded-tools/src/hardware-context/source-store.ts";

const workerPath = fileURLToPath(new URL(
    "../../../packages/embedded-tools/src/hardware-context/parse-worker.ts", import.meta.url));
const publicAuthority: ParseWorkerAuthority = {
    principal: { rootId: "root-test", principalIdentity: "test" },
    sourceScope: { kind: "public" },
};

function publicAuthorityWithStore(sourceStoreDirectory: string): ParseWorkerAuthority {
    return { ...publicAuthority, sourceStoreDirectory };
}

function localAuthority(rootId: string, principalIdentity: string, sourceStoreDirectory?: string): ParseWorkerAuthority {
    return {
        principal: { rootId, principalIdentity },
        sourceScope: { kind: "root-local", rootId, principalIdentity },
        ...(sourceStoreDirectory === undefined ? {} : { sourceStoreDirectory }),
    };
}
const netlist = [
    "(export (version D)",
    "  (components",
    "    (comp (ref U1) (value 74LS00) (footprint DIP14)))",
    "  (nets",
    "    (net (code 1) (name VCC)",
    "      (node (ref U1) (pin 14)))))",
].join("\n");

function scratch(t: TestContext): string {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-parse-worker-"));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    return directory;
}

function request(overrides: Record<string, unknown> = {}): Record<string, unknown> {
    const bytes = Buffer.from(netlist, "utf8");
    return {
        source: {
            sourceId: "src-worker-1",
            contentDigest: createHash("sha256").update(bytes).digest("hex"),
            format: "kicad-netlist",
            parserVersion: "kicad-netlist/1",
            project: "project-1",
            target: "target-1",
            boardRevision: "A",
            scope: { kind: "public" },
            status: "active",
            registeredAt: "2026-12-13T00:00:00.000Z",
        },
        revision: 1,
        fileName: "board.net",
        contentBase64: bytes.toString("base64"),
        ...overrides,
    };
}

function runWorkerFile(requestPath: string, authority?: ParseWorkerAuthority): Promise<{ status: number | null; stdout: string }> {
    return new Promise((resolve, reject) => {
        let entryPath = workerPath;
        if (authority !== undefined) {
            entryPath = join(dirname(requestPath), `${authority.principal.principalIdentity}-authorized-worker.mjs`);
            writeFileSync(entryPath, [
                'import { readFileSync } from "node:fs";',
                `import { runParseWorker } from ${JSON.stringify(pathToFileURL(workerPath).href)};`,
                'const request = JSON.parse(readFileSync(process.argv[2], "utf8"));',
                `const result = runParseWorker(request, ${JSON.stringify(authority)});`,
                'process.stdout.write(JSON.stringify(result) + "\\n");',
            ].join("\n"), "utf8");
        }
        const child = spawn(process.execPath, [entryPath, requestPath], { windowsHide: true });
        let stdout = "";
        child.stdout.setEncoding("utf8").on("data", (chunk: string) => { stdout += chunk; });
        child.once("error", reject);
        child.once("close", (status) => resolve({ status, stdout }));
    });
}

test("E17 parse worker projects a registered source", () => {
    const result = runParseWorker(request());
    assert.equal(result.ok, true);
    if (!result.ok) return;
    assert.equal(result.context.status, "parsed");
    assert.equal(result.context.components.length, 1);
    assert.equal(result.context.components[0]!.ref, "U1");
    assert.equal(result.context.source.sourceId, "src-worker-1");
});

test("E17 parse worker rejects mismatched bytes, inactive sources and malformed requests", () => {
    const mismatch = runParseWorker(request({ contentBase64: Buffer.from("(export (version D))").toString("base64") }));
    assert.equal(mismatch.ok, false);
    if (!mismatch.ok) assert.equal(mismatch.code, "ContextMismatch");

    const base = request();
    const revoked = runParseWorker({ ...base, source: { ...base.source as object, status: "revoked" } });
    assert.equal(revoked.ok, false);
    if (!revoked.ok) assert.equal(revoked.code, "ContextInvalid");

    for (const garbage of [null, [], 42, "request", { revision: 1 }]) {
        const result = runParseWorker(garbage);
        assert.equal(result.ok, false);
        if (!result.ok) assert.equal(result.code, "WorkerRequestInvalid");
    }
    const fractional = runParseWorker({ ...base, revision: 1.5 });
    assert.equal(fractional.ok, false);
    if (!fractional.ok) assert.equal(fractional.code, "WorkerRequestInvalid");
});

test("E17 parse worker binds root-local source scope to trusted caller identity", () => {
    const base = request();
    const rootLocal = request({
        source: { ...base.source as object,
            scope: { kind: "root-local", rootId: "root-alice", principalIdentity: "alice" } },
    });

    const untrusted = runParseWorker(rootLocal);
    assert.equal(untrusted.ok, false);
    if (!untrusted.ok) assert.equal(untrusted.code, "SourceScopeDenied");

    const otherPrincipal = runParseWorker(rootLocal, {
        principal: { rootId: "root-bob", principalIdentity: "bob" },
        sourceScope: { kind: "root-local", rootId: "root-alice", principalIdentity: "alice" },
    });
    assert.equal(otherPrincipal.ok, false);
    if (!otherPrincipal.ok) assert.equal(otherPrincipal.code, "SourceScopeDenied");

    const authorized = runParseWorker(rootLocal, {
        principal: { rootId: "root-alice", principalIdentity: "alice" },
        sourceScope: { kind: "root-local", rootId: "root-alice", principalIdentity: "alice" },
    });
    assert.equal(authorized.ok, true);

    const scopeEscalation = runParseWorker(base, {
        principal: { rootId: "root-alice", principalIdentity: "alice" },
        sourceScope: { kind: "root-local", rootId: "root-alice", principalIdentity: "alice" },
    });
    assert.equal(scopeEscalation.ok, false);
    if (!scopeEscalation.ok) assert.equal(scopeEscalation.code, "SourceScopeDenied");
});

test("E17 parse worker reports invalid UTF-8 as a structured context rejection", () => {
    const base = request();
    const bytes = Buffer.from([0xc3, 0x28]);
    const result = runParseWorker({
        ...base,
        contentBase64: bytes.toString("base64"),
        source: { ...base.source as object, contentDigest: createHash("sha256").update(bytes).digest("hex") },
    });
    assert.equal(result.ok, false);
    if (!result.ok) assert.equal(result.code, "ContextInvalid");
});

test("E17 parse worker bounds the base64 transport before decoding", () => {
    const result = runParseWorker(request({ contentBase64: "A".repeat(maxParseWorkerBase64Chars + 1) }));
    assert.equal(result.ok, false);
    if (!result.ok) assert.equal(result.code, "WorkerRequestTooLarge");
});

test("E17 parse worker entry reads one request file and prints one JSON result", (t: TestContext) => {
    const directory = scratch(t);
    const requestPath = join(directory, "request.json");
    writeFileSync(requestPath, JSON.stringify(request()));
    const worked = spawnSync(process.execPath, [workerPath, requestPath], { encoding: "utf8", windowsHide: true });
    assert.equal(worked.status, 0);
    const ok = JSON.parse(worked.stdout.trim());
    assert.equal(ok.ok, true);
    assert.equal(ok.context.status, "parsed");

    const missing = spawnSync(process.execPath, [workerPath], { encoding: "utf8", windowsHide: true });
    assert.equal(missing.status, 2);
    assert.equal(JSON.parse(missing.stdout.trim()).code, "WorkerRequestUnreadable");

    writeFileSync(requestPath, "{not json");
    const malformed = spawnSync(process.execPath, [workerPath, requestPath], { encoding: "utf8", windowsHide: true });
    assert.equal(malformed.status, 2);
    assert.equal(JSON.parse(malformed.stdout.trim()).code, "WorkerRequestInvalid");

    const privateSource = request({ source: {
        ...request().source as object,
        scope: { kind: "root-local", rootId: "root-alice", principalIdentity: "alice" },
    } });
    writeFileSync(requestPath, JSON.stringify(privateSource));
    const denied = spawnSync(process.execPath, [workerPath, requestPath], { encoding: "utf8", windowsHide: true });
    assert.equal(denied.status, 0);
    assert.equal(JSON.parse(denied.stdout.trim()).code, "SourceScopeDenied");
});

test("E17 parse worker registers a source before parsing", t => {
    const directory = scratch(t);
    const store = join(directory, "source-store");
    const authority = publicAuthorityWithStore(store);
    const first = runParseWorker(request(), authority);
    assert.equal(first.ok, true);
    if (!first.ok) return;
    assert.equal(first.registered, true);
    assert.equal(first.context.source.sourceId, "src-worker-1");
    assert.ok(existsSync(join(store, "sources")));
    const again = runParseWorker(request(), authority);
    assert.equal(again.ok, true);
    if (!again.ok) return;
    assert.equal(again.registered, true, "an identical re-registration is idempotent");
});

test("E17 parse worker rejects conflicting registrations", t => {
    const directory = scratch(t);
    const store = join(directory, "source-store");
    const authority = publicAuthorityWithStore(store);
    assert.equal(runParseWorker(request(), authority).ok, true);
    const alternate = [
        "(export (version D)",
        "  (components",
        "    (comp (ref U2) (value 74LS02)))",
        "  (nets",
        "    (net (code 1) (name GND)",
        "      (node (ref U2) (pin 7)))))",
    ].join("\n");
    const alternateBytes = Buffer.from(alternate, "utf8");
    const conflicting = runParseWorker(request({
        fileName: "alternate.net",
        contentBase64: alternateBytes.toString("base64"),
        source: { ...request().source as object,
            contentDigest: createHash("sha256").update(alternateBytes).digest("hex") },
    }), authority);
    assert.equal(conflicting.ok, false);
    if (!conflicting.ok) assert.equal(conflicting.code, "SourceConflict");
});

test("E17 parse worker only writes to the Host-bound source store", t => {
    const directory = scratch(t);
    const trustedStore = join(directory, "trusted-store");
    const redirectedStore = join(directory, "redirected-store");
    const redirected = runParseWorker(request({ sourceStoreDirectory: redirectedStore }),
        publicAuthorityWithStore(trustedStore));
    assert.equal(redirected.ok, false);
    if (!redirected.ok) assert.equal(redirected.code, "WorkerRequestInvalid");
    assert.equal(existsSync(trustedStore), false);
    assert.equal(existsSync(redirectedStore), false);

    const accepted = runParseWorker(request(), publicAuthorityWithStore(trustedStore));
    assert.equal(accepted.ok, true);
    assert.equal(existsSync(join(trustedStore, "sources")), true);
    assert.equal(existsSync(redirectedStore), false);
});

test("E17 parse worker never registers a source whose bytes fail verification", t => {
    const directory = scratch(t);
    const store = join(directory, "source-store");
    const mismatched = runParseWorker(request({
        contentBase64: Buffer.from("(export (version D))").toString("base64"),
    }), publicAuthorityWithStore(store));
    assert.equal(mismatched.ok, false);
    if (!mismatched.ok) assert.equal(mismatched.code, "ContextMismatch");
    const sources = join(store, "sources");
    const records = existsSync(sources) ? readdirSync(sources).filter(entry => entry.endsWith(".json")) : [];
    assert.deepEqual(records, [], "a failed verification must not pin a source record");
    const recovered = runParseWorker(request(), publicAuthorityWithStore(store));
    assert.equal(recovered.ok, true, "the same source registers normally after a failed attempt");
});

test("E17 parse worker keeps the durable registration timestamp on replay", t => {
    const directory = scratch(t);
    const store = join(directory, "source-store");
    const authority = publicAuthorityWithStore(store);
    assert.equal(runParseWorker(request(), authority).ok, true);
    const sources = join(store, "sources");
    const recordFile = readdirSync(sources).find(entry => entry.endsWith(".json"))!;
    assert.equal(JSON.parse(readFileSync(join(sources, recordFile), "utf8")).record.registeredAt, "2026-12-13T00:00:00.000Z");
    const replay = runParseWorker(request({
        source: { ...request().source as object, registeredAt: "2026-12-14T00:00:00.000Z" },
    }), authority);
    assert.equal(replay.ok, true);
    if (!replay.ok) return;
    assert.equal(replay.registered, true);
    assert.equal(JSON.parse(readFileSync(join(sources, recordFile), "utf8")).record.registeredAt,
        "2026-12-13T00:00:00.000Z", "an idempotent replay keeps the durable timestamp");
});

test("E17 concurrent user parses keep source scopes and durable contexts isolated", async (t: TestContext) => {
    const directory = scratch(t);
    const store = join(directory, "shared-source-store");
    const aliceRequest = request({
        source: { ...request().source as object, sourceId: "alice-source",
            scope: { kind: "root-local", rootId: "root-alice", principalIdentity: "alice" } },
    });
    const bobRequest = request({
        source: { ...request().source as object, sourceId: "bob-source",
            scope: { kind: "root-local", rootId: "root-bob", principalIdentity: "bob" } },
    });
    const alicePath = join(directory, "alice-request.json");
    const bobPath = join(directory, "bob-request.json");
    writeFileSync(alicePath, JSON.stringify(aliceRequest));
    writeFileSync(bobPath, JSON.stringify(bobRequest));

    const [aliceRun, bobRun] = await Promise.all([
        runWorkerFile(alicePath, localAuthority("root-alice", "alice", store)),
        runWorkerFile(bobPath, localAuthority("root-bob", "bob", store)),
    ]);
    assert.equal(aliceRun.status, 0);
    assert.equal(bobRun.status, 0);
    const alice = JSON.parse(aliceRun.stdout.trim());
    const bob = JSON.parse(bobRun.stdout.trim());
    assert.equal(alice.ok, true);
    assert.equal(bob.ok, true);
    assert.notEqual(alice.context.digest, bob.context.digest);
    assert.deepEqual(alice.context.source.scope,
        { kind: "root-local", rootId: "root-alice", principalIdentity: "alice" });
    assert.deepEqual(bob.context.source.scope,
        { kind: "root-local", rootId: "root-bob", principalIdentity: "bob" });

    const sources = new FileHardwareSourceStore(store, { create: false });
    assert.deepEqual(sources.query({ rootId: "root-alice", principalIdentity: "alice" })
        .map((source) => source.sourceId), ["alice-source"]);
    assert.deepEqual(sources.query({ rootId: "root-bob", principalIdentity: "bob" })
        .map((source) => source.sourceId), ["bob-source"]);
});
