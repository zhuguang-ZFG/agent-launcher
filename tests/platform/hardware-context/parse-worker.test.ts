// E17 parse worker: structured rejection instead of worker crashes, with a
// controlled file-in/JSON-out entry the Host can later spawn as a sidecar.
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { existsSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test, { type TestContext } from "node:test";
import { maxParseWorkerBase64Chars, runParseWorker }
    from "../../../packages/embedded-tools/src/hardware-context/parse-worker.ts";

const workerPath = fileURLToPath(new URL(
    "../../../packages/embedded-tools/src/hardware-context/parse-worker.ts", import.meta.url));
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
});

test("E17 parse worker registers a source before parsing", t => {
    const directory = scratch(t);
    const store = join(directory, "source-store");
    const first = runParseWorker(request({ sourceStoreDirectory: store }));
    assert.equal(first.ok, true);
    if (!first.ok) return;
    assert.equal(first.registered, true);
    assert.equal(first.context.source.sourceId, "src-worker-1");
    assert.ok(existsSync(join(store, "sources")));
    const again = runParseWorker(request({ sourceStoreDirectory: store }));
    assert.equal(again.ok, true);
    if (!again.ok) return;
    assert.equal(again.registered, true, "an identical re-registration is idempotent");
});

test("E17 parse worker rejects conflicting registrations and relative store roots", t => {
    const directory = scratch(t);
    const store = join(directory, "source-store");
    assert.equal(runParseWorker(request({ sourceStoreDirectory: store })).ok, true);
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
        sourceStoreDirectory: store,
        fileName: "alternate.net",
        contentBase64: alternateBytes.toString("base64"),
        source: { ...request().source as object,
            contentDigest: createHash("sha256").update(alternateBytes).digest("hex") },
    }));
    assert.equal(conflicting.ok, false);
    if (!conflicting.ok) assert.equal(conflicting.code, "SourceConflict");
    const relative = runParseWorker(request({ sourceStoreDirectory: "source-store" }));
    assert.equal(relative.ok, false);
    if (!relative.ok) assert.equal(relative.code, "WorkerRequestInvalid");
});

test("E17 parse worker never registers a source whose bytes fail verification", t => {
    const directory = scratch(t);
    const store = join(directory, "source-store");
    const mismatched = runParseWorker(request({
        sourceStoreDirectory: store,
        contentBase64: Buffer.from("(export (version D))").toString("base64"),
    }));
    assert.equal(mismatched.ok, false);
    if (!mismatched.ok) assert.equal(mismatched.code, "ContextMismatch");
    const sources = join(store, "sources");
    const records = existsSync(sources) ? readdirSync(sources).filter(entry => entry.endsWith(".json")) : [];
    assert.deepEqual(records, [], "a failed verification must not pin a source record");
    const recovered = runParseWorker(request({ sourceStoreDirectory: store }));
    assert.equal(recovered.ok, true, "the same source registers normally after a failed attempt");
});

test("E17 parse worker keeps the durable registration timestamp on replay", t => {
    const directory = scratch(t);
    const store = join(directory, "source-store");
    assert.equal(runParseWorker(request({ sourceStoreDirectory: store })).ok, true);
    const sources = join(store, "sources");
    const recordFile = readdirSync(sources).find(entry => entry.endsWith(".json"))!;
    assert.equal(JSON.parse(readFileSync(join(sources, recordFile), "utf8")).record.registeredAt, "2026-12-13T00:00:00.000Z");
    const replay = runParseWorker(request({
        sourceStoreDirectory: store,
        source: { ...request().source as object, registeredAt: "2026-12-14T00:00:00.000Z" },
    }));
    assert.equal(replay.ok, true);
    if (!replay.ok) return;
    assert.equal(replay.registered, true);
    assert.equal(JSON.parse(readFileSync(join(sources, recordFile), "utf8")).record.registeredAt,
        "2026-12-13T00:00:00.000Z", "an idempotent replay keeps the durable timestamp");
});
