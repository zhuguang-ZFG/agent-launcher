// F13/S04 setup 首配（非秘密切片）：--input-file 草稿不標健康；--probe 可達才綁定；
// 秘密欄位拒絕；既有綁定不默默覆寫；重跑冪等。探測目標是本機 transient HTTP server，無外部網路。
// INTEGRATION exception (timers): probe server exercises the real HTTP clock/timeout path.

import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { createServer } from "node:http";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { applySetup, parseSetupInput } from "../../../apps/cli/src/setup.mjs";
import { spawn } from "node:child_process";
import { cliEntry, fixture } from "./harness.ts";

/** 異步子進程跑 CLI：同步 spawnSync 會阻塞父進程事件循環，使同進程探測 server 無法回應（必須用 runAsync 形狀）。 */
function runSetupAsync(root: string, env: Record<string, string | undefined>, args: string[]): Promise<{ status: number; stdout: string; stderr: string }> {
    return new Promise((resolve, reject) => {
        const child = spawn(process.execPath, [cliEntry, ...args], {
            cwd: root,
            env: { ...env, NODE_OPTIONS: "", NO_PROXY: "127.0.0.1,localhost" },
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
        child.once("close", (code) => resolve({ status: code ?? -1, stdout, stderr }));
        child.stdin.end();
    });
}

async function probeServer(t: TestContext, { delayMs = 0 } = {}): Promise<string> {
    const server = createServer((req, res) => {
        // INTEGRATION exception (timers): genuine concurrency/latency probes need a real delayed response;
        // fake timers cannot drive the child process clock. Delay is bounded (≤600ms) and only in lock tests.
        const respond = () => {
            if (req.url === "/v1/models") {
                res.writeHead(200, { "content-type": "application/json" });
                res.end(JSON.stringify({ data: [{ id: "mock-model" }, { id: "other-model" }] }));
            } else {
                res.writeHead(404, { "content-type": "application/json" });
                res.end("{}");
            }
        };
        if (delayMs > 0) setTimeout(respond, delayMs); else respond();
    });
    await new Promise<void>((resolve, reject) => {
        server.once("error", reject);
        server.listen(0, "127.0.0.1", () => resolve());
    });
    t.after(() => new Promise<void>((resolve) => server.close(() => resolve())));
    const address = server.address();
    assert.ok(address && typeof address === "object");
    return `http://127.0.0.1:${address.port}/v1`;
}

function writeSetupInput(dir: string, name: string, value: unknown): string {
    const file = join(dir, name);
    writeFileSync(file, JSON.stringify(value));
    return file;
}

function inputJson(endpoint: string, extra: Record<string, unknown> = {}): unknown {
    return { provider: { id: "probe-provider", protocol: "openai-completions", endpoint, model: "mock-model", ...extra } };
}

test("setup --input-file without probe writes draft only and never claims healthy", (t) => {
    const { root, run, env } = fixture(t);
    const agentDir = env.EMBIT_CODING_AGENT_DIR!;
    const file = writeSetupInput(root, "setup-input.json", inputJson("http://127.0.0.1:9/v1"));
    const result = run(["setup", "--input-file", file, "--json"]);
    assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
    const receipt = JSON.parse(result.stdout);
    assert.equal(receipt.state, "completed");
    assert.equal(receipt.data.action.mode, "draft");
    assert.equal(receipt.data.action.healthy, false);
    assert.equal(receipt.data.action.probe.attempted, false);
    assert.equal(existsSync(join(agentDir, "models.json")), false);
    const draft = JSON.parse(readFileSync(join(agentDir, "setup-draft.json"), "utf8"));
    assert.equal(draft.state, "draft");
    assert.equal(draft.healthy, false);
    assert.equal(draft.provider.endpoint, "http://127.0.0.1:9/v1");
});

test("setup --probe binds on reachable endpoint, rerun idempotent, different binding refused without --overwrite", async (t) => {
    const { root, run, env } = fixture(t);
    const agentDir = env.EMBIT_CODING_AGENT_DIR!;
    const endpoint = await probeServer(t);
    const file = writeSetupInput(root, "setup-input.json", inputJson(endpoint, { credentialRef: "cred-1" }));
    const first = await runSetupAsync(root, env, ["setup", "--input-file", file, "--probe", "--json"]);
    assert.equal(first.status, 0, `${first.stdout}\n${first.stderr}`);
    const firstReceipt = JSON.parse(first.stdout);
    assert.equal(firstReceipt.data.action.mode, "bound");
    assert.equal(firstReceipt.data.action.healthy, true);
    assert.equal(firstReceipt.data.action.credentialRef, "cred-1");
    assert.match(firstReceipt.data.action.credentialResolution, /仅记录 CredentialRef，未解析/);
    assert.doesNotMatch(firstReceipt.data.action.credentialResolution, /由 Host 解析/);
    assert.equal(firstReceipt.data.action.probe.status, 200);
    assert.equal(firstReceipt.data.action.endpointReachable, true);
    assert.equal(firstReceipt.data.action.modelVerified, true);
    const modelsBytes = readFileSync(join(agentDir, "models.json"), "utf8");
    const settings = JSON.parse(readFileSync(join(agentDir, "settings.json"), "utf8"));
    assert.equal(settings.defaultProvider, "probe-provider");
    assert.equal(settings.defaultModel, "mock-model");
    assert.ok(!modelsBytes.includes("cred-1"), "credential ref must not be written as secret material");

    const rerun = await runSetupAsync(root, env, ["setup", "--input-file", file, "--probe", "--json"]);
    assert.equal(rerun.status, 0, `${rerun.stdout}\n${rerun.stderr}`);
    assert.equal(JSON.parse(rerun.stdout).data.action.mode, "already-bound");
    assert.equal(readFileSync(join(agentDir, "models.json"), "utf8"), modelsBytes);

    const other = writeSetupInput(root, "setup-input-2.json", inputJson(endpoint, { model: "other-model" }));
    const refused = await runSetupAsync(root, env, ["setup", "--input-file", other, "--probe", "--json"]);
    assert.notEqual(refused.status, 0);
    assert.equal(readFileSync(join(agentDir, "models.json"), "utf8"), modelsBytes, "refusal preserves existing binding");

    const overwritten = await runSetupAsync(root, env, ["setup", "--input-file", other, "--probe", "--overwrite", "--json"]);
    assert.equal(overwritten.status, 0, `${overwritten.stdout}\n${overwritten.stderr}`);
    assert.match(readFileSync(join(agentDir, "models.json"), "utf8"), /other-model/);
});

test("setup staged commit failure rolls back: no half-bound models/settings and no temp litter", async (t) => {
    const { root, run, env } = fixture(t);
    const agentDir = env.EMBIT_CODING_AGENT_DIR!;
    mkdirSync(agentDir, { recursive: true });
    // Failure injection: settings.json target is a directory, so staging/backup or rename must fail
    // before any binding file is committed; rollback must leave the agent dir exactly as before.
    mkdirSync(join(agentDir, "settings.json"));
    const endpoint = await probeServer(t);
    const file = writeSetupInput(root, "setup-input.json", inputJson(endpoint));
    const result = await runSetupAsync(root, env, ["setup", "--input-file", file, "--probe", "--overwrite", "--json"]);
    assert.notEqual(result.status, 0, `${result.stdout}\n${result.stderr}`);
    assert.match(`${result.stdout}\n${result.stderr}`, /OperationFailed/, `expected atomic rollback failure, got: ${result.stdout}\n${result.stderr}`);
    assert.equal(existsSync(join(agentDir, "models.json")), false, "rollback must not leave half-bound models.json");
    assert.equal(existsSync(join(agentDir, "setup-draft.json")), false);
    const litter = readdirSync(agentDir).filter((name) => name.includes(".tmp") || name.includes(".bak"));
    assert.deepEqual(litter, [], "rollback must clean staged temp/backup files");
});

test("setup crash recovery: leftover journal rolls mixed binding back to backups on next apply", (t) => {
    const { root, run, env } = fixture(t);
    const agentDir = env.EMBIT_CODING_AGENT_DIR!;
    mkdirSync(agentDir, { recursive: true });
    const oldModels = `${JSON.stringify({ providers: { old: { baseUrl: "http://127.0.0.1:1/v1", api: "openai-completions", models: [] } } }, null, 2)}\n`;
    const newModels = `${JSON.stringify({ providers: { newp: { baseUrl: "http://127.0.0.1:2/v1", api: "openai-completions", models: [] } } }, null, 2)}\n`;
    const oldSettings = `${JSON.stringify({ defaultProvider: "old", defaultModel: "m" }, null, 2)}\n`;
    // Simulated crash mid-commit: models already renamed (new), settings still old, journal + backups remain.
    writeFileSync(join(agentDir, "models.json"), newModels);
    writeFileSync(join(agentDir, "settings.json"), oldSettings);
    writeFileSync(join(agentDir, ".models.json.11111111-2222-4333-8444-555555555555.bak"), oldModels);
    writeFileSync(join(agentDir, ".settings.json.11111111-2222-4333-8444-555555555555.bak"), oldSettings);
    writeFileSync(join(agentDir, "setup-transaction.json"), JSON.stringify({
        schemaVersion: 1, phase: "commit", id: "11111111-2222-4333-8444-555555555555",
        entries: [
            { name: "models.json", hadTarget: true, backup: ".models.json.11111111-2222-4333-8444-555555555555.bak", state: "pending" },
            { name: "settings.json", hadTarget: true, backup: ".settings.json.11111111-2222-4333-8444-555555555555.bak", state: "pending" },
            { name: "setup-draft.json", hadTarget: false, backup: null, state: "pending" },
        ],
    }));
    const file = writeSetupInput(root, "setup-input.json", inputJson("http://127.0.0.1:9/v1"));
    const result = run(["setup", "--input-file", file, "--json"]);
    assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
    assert.equal(readFileSync(join(agentDir, "models.json"), "utf8"), oldModels, "recovery must roll models back to backup");
    assert.equal(readFileSync(join(agentDir, "settings.json"), "utf8"), oldSettings);
    assert.equal(existsSync(join(agentDir, "setup-transaction.json")), false, "journal cleared after successful recovery");
    const litter = readdirSync(agentDir).filter((name) => name.includes(".tmp") || name.includes(".bak"));
    assert.deepEqual(litter, []);
    assert.equal(existsSync(join(agentDir, "setup-draft.json")), true, "draft written after recovery");
});

test("setup recovery rollback failure keeps backup and journal and reports their paths", (t) => {
    const { root, run, env } = fixture(t);
    const agentDir = env.EMBIT_CODING_AGENT_DIR!;
    mkdirSync(agentDir, { recursive: true });
    // Failure injection: restore target is a directory, rename backup -> target must fail;
    // backup + journal must be retained and the message must name their paths (no false "unchanged" claim).
    mkdirSync(join(agentDir, "models.json"));
    writeFileSync(join(agentDir, ".models.json.22222222-3333-4444-8555-666666666666.bak"), "old-models-bytes\n");
    writeFileSync(join(agentDir, "setup-transaction.json"), JSON.stringify({
        schemaVersion: 1, phase: "commit", id: "22222222-3333-4444-8555-666666666666",
        entries: [
            { name: "models.json", hadTarget: true, backup: ".models.json.22222222-3333-4444-8555-666666666666.bak", state: "pending" },
            { name: "settings.json", hadTarget: false, backup: null, state: "pending" },
            { name: "setup-draft.json", hadTarget: false, backup: null, state: "pending" },
        ],
    }));
    const file = writeSetupInput(root, "setup-input.json", inputJson("http://127.0.0.1:9/v1"));
    const result = run(["setup", "--input-file", file, "--json"]);
    assert.notEqual(result.status, 0, `${result.stdout}\n${result.stderr}`);
    const all = `${result.stdout}\n${result.stderr}`;
    assert.match(all, /\.models\.json\.22222222-3333-4444-8555-666666666666\.bak/, "failure must name the retained backup path");
    assert.match(all, /setup-transaction\.json/, "failure must name the retained journal path");
    assert.equal(readFileSync(join(agentDir, ".models.json.22222222-3333-4444-8555-666666666666.bak"), "utf8"), "old-models-bytes\n", "backup must be retained");
    assert.equal(existsSync(join(agentDir, "setup-transaction.json")), true, "journal must be retained for retry");
});

test("setup rejects tampered journals (traversal / unknown version / backup mismatch) with zero writes", (t) => {
    const { root, run, env } = fixture(t);
    const agentDir = env.EMBIT_CODING_AGENT_DIR!;
    mkdirSync(agentDir, { recursive: true });
    const outside = join(root, "outside-target.json");
    writeFileSync(outside, "DO-NOT-TOUCH\n");
    const uuid = "33333333-4444-4555-8666-777777777777";
    const cases: Array<[string, unknown]> = [
        ["traversal-name", { schemaVersion: 1, phase: "commit", id: uuid, entries: [{ name: "../outside-target.json", hadTarget: true, backup: `../outside-target.json.${uuid}.bak`, state: "pending" }] }],
        ["unknown-version", { schemaVersion: 99, phase: "commit", id: uuid, entries: [{ name: "models.json", hadTarget: true, backup: `.models.json.${uuid}.bak`, state: "pending" }] }],
        ["unknown-phase", { schemaVersion: 1, phase: "done", id: uuid, entries: [{ name: "setup-draft.json", hadTarget: false, backup: null, state: "pending" }] }],
        ["backup-mismatch", { schemaVersion: 1, phase: "commit", id: uuid, entries: [{ name: "models.json", hadTarget: true, backup: "../../outside-target.json", state: "pending" }] }],
        ["duplicate", { schemaVersion: 1, phase: "commit", id: uuid, entries: [{ name: "models.json", hadTarget: false, backup: null, state: "pending" }, { name: "models.json", hadTarget: false, backup: null, state: "pending" }] }],
        ["bad-uuid", { schemaVersion: 1, phase: "commit", id: "../escape", entries: [{ name: "models.json", hadTarget: false, backup: null, state: "pending" }] }],
        ["missing-settings-entry", { schemaVersion: 1, phase: "commit", id: uuid, entries: [{ name: "models.json", hadTarget: true, backup: `.models.json.${uuid}.bak`, state: "pending" }, { name: "setup-draft.json", hadTarget: false, backup: null, state: "pending" }] }],
        ["reordered", { schemaVersion: 1, phase: "commit", id: uuid, entries: [{ name: "settings.json", hadTarget: true, backup: `.settings.json.${uuid}.bak`, state: "pending" }, { name: "models.json", hadTarget: true, backup: `.models.json.${uuid}.bak`, state: "pending" }, { name: "setup-draft.json", hadTarget: false, backup: null, state: "pending" }] }],
    ];
    for (const [name, journal] of cases) {
        writeFileSync(join(agentDir, "setup-transaction.json"), JSON.stringify(journal));
        const file = writeSetupInput(root, `setup-${name}.json`, inputJson("http://127.0.0.1:9/v1"));
        const result = run(["setup", "--input-file", file, "--json"]);
        assert.notEqual(result.status, 0, `${name}: expected journal rejection`);
        assert.match(`${result.stdout}\n${result.stderr}`, /OperationFailed/, `${name}: expected OperationFailed`);
        assert.equal(readFileSync(outside, "utf8"), "DO-NOT-TOUCH\n", `${name}: outside file must be untouched`);
        assert.equal(existsSync(join(agentDir, "setup-transaction.json")), true, `${name}: journal retained`);
        assert.equal(existsSync(join(agentDir, "setup-draft.json")), false, `${name}: zero writes before validation passes`);
        assert.equal(existsSync(join(agentDir, "models.json")), false);
    }
});

test("setup recovery: staging-phase journal without backups clears safely; commit-phase missing backup is retained unrecovered", (t) => {
    const { root, run, env } = fixture(t);
    const agentDir = env.EMBIT_CODING_AGENT_DIR!;
    mkdirSync(agentDir, { recursive: true });
    const stagingId = "44444444-5555-4666-8777-888888888888";
    const oldModels = "OLD-MODELS\n";
    writeFileSync(join(agentDir, "models.json"), oldModels);
    writeFileSync(join(agentDir, "setup-transaction.json"), JSON.stringify({
        schemaVersion: 1, phase: "staging", id: stagingId,
        entries: [
            { name: "models.json", hadTarget: true, backup: `.models.json.${stagingId}.bak`, state: "pending" },
            { name: "settings.json", hadTarget: false, backup: null, state: "pending" },
            { name: "setup-draft.json", hadTarget: false, backup: null, state: "pending" },
        ],
    }));
    const file = writeSetupInput(root, "setup-input.json", inputJson("http://127.0.0.1:9/v1"));
    const stagingRun = run(["setup", "--input-file", file, "--json"]);
    assert.equal(stagingRun.status, 0, `${stagingRun.stdout}\n${stagingRun.stderr}`);
    assert.equal(readFileSync(join(agentDir, "models.json"), "utf8"), oldModels, "staging crash: targets untouched");
    assert.equal(existsSync(join(agentDir, "setup-transaction.json")), false);

    const commitId = "55555555-6666-4777-8888-999999999999";
    const newModels = "NEW-MODELS\n";
    writeFileSync(join(agentDir, "models.json"), newModels);
    writeFileSync(join(agentDir, "setup-transaction.json"), JSON.stringify({
        schemaVersion: 1, phase: "commit", id: commitId,
        entries: [
            { name: "models.json", hadTarget: true, backup: `.models.json.${commitId}.bak`, state: "pending" },
            { name: "settings.json", hadTarget: false, backup: null, state: "pending" },
            { name: "setup-draft.json", hadTarget: false, backup: null, state: "pending" },
        ],
    }));
    const commitRun = run(["setup", "--input-file", file, "--json"]);
    assert.notEqual(commitRun.status, 0, `${commitRun.stdout}\n${commitRun.stderr}`);
    const all = `${commitRun.stdout}\n${commitRun.stderr}`;
    assert.match(all, /備份 .* 不存在/);
    assert.match(all, /未恢復/);
    assert.equal(readFileSync(join(agentDir, "models.json"), "utf8"), newModels, "commit-phase missing backup: target left as-is and reported unrecovered");
    assert.equal(existsSync(join(agentDir, "setup-transaction.json")), true, "journal retained");
});

test("setup recovery: restoring-state entry with consumed backup is treated as already restored", (t) => {
    const { root, run, env } = fixture(t);
    const agentDir = env.EMBIT_CODING_AGENT_DIR!;
    mkdirSync(agentDir, { recursive: true });
    const id = "66666666-7777-4888-8999-000000000000";
    const oldModels = "OLD-MODELS\n";
    // Crash window: restoring was persisted, rename consumed the backup, process died before journal shrink.
    writeFileSync(join(agentDir, "models.json"), oldModels);
    writeFileSync(join(agentDir, "setup-transaction.json"), JSON.stringify({
        schemaVersion: 1, phase: "commit", id,
        entries: [
            { name: "models.json", hadTarget: true, backup: `.models.json.${id}.bak`, state: "restoring" },
            { name: "settings.json", hadTarget: false, backup: null, state: "pending" },
            { name: "setup-draft.json", hadTarget: false, backup: null, state: "pending" },
        ],
    }));
    const file = writeSetupInput(root, "setup-input.json", inputJson("http://127.0.0.1:9/v1"));
    const result = run(["setup", "--input-file", file, "--json"]);
    assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
    assert.equal(readFileSync(join(agentDir, "models.json"), "utf8"), oldModels);
    assert.equal(existsSync(join(agentDir, "setup-transaction.json")), false, "restoring+missing backup must clear journal, not block forever");
});

test("setup recovery: restoring entry with neither backup nor target is retained unrecovered", (t) => {
    const { root, run, env } = fixture(t);
    const agentDir = env.EMBIT_CODING_AGENT_DIR!;
    mkdirSync(agentDir, { recursive: true });
    const id = "77777777-8888-4999-8aaa-bbbbbbbbbbbb";
    writeFileSync(join(agentDir, "setup-transaction.json"), JSON.stringify({
        schemaVersion: 1, phase: "commit", id,
        entries: [
            { name: "models.json", hadTarget: true, backup: `.models.json.${id}.bak`, state: "restoring" },
            { name: "settings.json", hadTarget: false, backup: null, state: "pending" },
            { name: "setup-draft.json", hadTarget: false, backup: null, state: "pending" },
        ],
    }));
    const file = writeSetupInput(root, "setup-input.json", inputJson("http://127.0.0.1:9/v1"));
    const result = run(["setup", "--input-file", file, "--json"]);
    assert.notEqual(result.status, 0, `${result.stdout}\n${result.stderr}`);
    const all = `${result.stdout}\n${result.stderr}`;
    assert.match(all, /未恢復/);
    assert.equal(existsSync(join(agentDir, "setup-transaction.json")), true, "damaged restoring state must retain journal");
    assert.equal(existsSync(join(agentDir, "models.json")), false);
    assert.equal(existsSync(join(agentDir, "setup-draft.json")), false, "zero writes beyond retained journal");
});

test("setup reachable endpoint without the selected model in /models does not bind or claim healthy", async (t) => {
    const { root, run, env } = fixture(t);
    const agentDir = env.EMBIT_CODING_AGENT_DIR!;
    const endpoint = await probeServer(t);
    const file = writeSetupInput(root, "setup-input.json", inputJson(endpoint, { model: "absent-model" }));
    const result = await runSetupAsync(root, env, ["setup", "--input-file", file, "--probe", "--json"]);
    assert.notEqual(result.status, 0, `${result.stdout}\n${result.stderr}`);
    const receipt = JSON.parse(result.stdout);
    assert.equal(receipt.state, "unavailable");
    assert.equal(receipt.data.action.healthy, false);
    assert.equal(receipt.data.action.endpointReachable, true);
    assert.equal(receipt.data.action.modelVerified, false);
    assert.equal(receipt.data.action.mode, "draft");
    assert.equal(existsSync(join(agentDir, "models.json")), false);
    const draft = JSON.parse(readFileSync(join(agentDir, "setup-draft.json"), "utf8"));
    assert.equal(draft.state, "probe-failed");
    assert.equal(draft.probe.endpointReachable, true);
    assert.equal(draft.probe.modelVerified, false);
});

test("setup lock rejects a concurrent second transaction while the first probe is in flight", async (t) => {
    const { root, run, env } = fixture(t);
    const agentDir = env.EMBIT_CODING_AGENT_DIR!;
    const endpoint = await probeServer(t, { delayMs: 1200 });
    const file = writeSetupInput(root, "setup-input.json", inputJson(endpoint));
    const first = runSetupAsync(root, env, ["setup", "--input-file", file, "--probe", "--json"]);
    // INTEGRATION exception (timers): real overlapping child processes need a real overlap window.
    await new Promise((resolve) => setTimeout(resolve, 400));
    const second = await runSetupAsync(root, env, ["setup", "--input-file", file, "--probe", "--json"]);
    assert.notEqual(second.status, 0);
    assert.match(`${second.stdout}\n${second.stderr}`, /OperationFailed/);
    assert.match(`${second.stdout}\n${second.stderr}`, /另一個 setup 事務正在進行/);
    const firstResult = await first;
    assert.equal(firstResult.status, 0, `${firstResult.stdout}\n${firstResult.stderr}`);
    assert.equal(JSON.parse(firstResult.stdout).data.action.mode, "bound");
    assert.equal(existsSync(join(agentDir, ".setup.lock")), false, "lock released after transaction");
});

test("applySetup rollback restores both old files byte-for-byte when the second rename fails", async (t) => {
    const dir = mkdtempSync(join(tmpdir(), "embit-setup-rollback-"));
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    const oldModels = "OLD-MODELS\n";
    const oldSettings = "OLD-SETTINGS\n";
    writeFileSync(join(dir, "models.json"), oldModels);
    writeFileSync(join(dir, "settings.json"), oldSettings);
    const config = parseSetupInput(inputJson("http://127.0.0.1:9/v1"));
    const probe = { attempted: true, ok: true, endpointReachable: true, modelVerified: true, status: 200, detail: "ok" };
    assert.throws(
        () => applySetup({ dir, config, probe, overwrite: true, failRenameFor: "settings.json" }),
        /OperationFailed|整批回滾/,
    );
    assert.equal(readFileSync(join(dir, "models.json"), "utf8"), oldModels, "first committed file must be restored byte-for-byte");
    assert.equal(readFileSync(join(dir, "settings.json"), "utf8"), oldSettings);
    assert.equal(existsSync(join(dir, "setup-transaction.json")), false);
    const litter = readdirSync(dir).filter((name) => name.includes(".tmp") || name.includes(".bak"));
    assert.deepEqual(litter, []);
});
test("setup --probe failure keeps draft, creates no binding, exits unavailable", (t) => {
    const { root, run, env } = fixture(t);
    const agentDir = env.EMBIT_CODING_AGENT_DIR!;
    const file = writeSetupInput(root, "setup-input.json", inputJson("http://127.0.0.1:9/v1"));
    const result = run(["setup", "--input-file", file, "--probe", "--json"]);
    assert.notEqual(result.status, 0);
    const receipt = JSON.parse(result.stdout);
    assert.equal(receipt.state, "unavailable");
    assert.equal(receipt.data.action.healthy, false);
    assert.equal(existsSync(join(agentDir, "models.json")), false);
    const draft = JSON.parse(readFileSync(join(agentDir, "setup-draft.json"), "utf8"));
    assert.equal(draft.state, "probe-failed");
});

test("setup rejects secret-bearing and unknown fields without writing files", (t) => {
    const { root, run, env } = fixture(t);
    const agentDir = env.EMBIT_CODING_AGENT_DIR!;
    const secret = writeSetupInput(root, "setup-secret.json", inputJson("http://127.0.0.1:9/v1", { apiKey: "sk-should-not-appear" }));
    const rejected = run(["setup", "--input-file", secret, "--json"]);
    assert.equal(rejected.status, 2, `${rejected.stdout}\n${rejected.stderr}`);
    assert.ok(!`${rejected.stdout}\n${rejected.stderr}`.includes("sk-should-not-appear"), "secret must never echo");
    assert.equal(existsSync(join(agentDir, "setup-draft.json")), false);

    const unknown = writeSetupInput(root, "setup-unknown.json", { ...(inputJson("http://127.0.0.1:9/v1") as object), surprise: true });
    const unknownResult = run(["setup", "--input-file", unknown, "--json"]);
    assert.equal(unknownResult.status, 2);
    assert.equal(existsSync(join(agentDir, "setup-draft.json")), false);
});

test("setup rejects credential-bearing endpoints (userinfo / secret query / fragment) with zero writes", (t) => {
    const { root, run, env } = fixture(t);
    const agentDir = env.EMBIT_CODING_AGENT_DIR!;
    const cases: Array<[string, string]> = [
        ["userinfo", "http://user:hunter2-secret@127.0.0.1:9/v1"],
        ["query", "http://127.0.0.1:9/v1?api_key=sk-query-secret"],
        ["fragment", "http://127.0.0.1:9/v1#access_token=frag-secret"],
    ];
    for (const [name, endpoint] of cases) {
        const file = writeSetupInput(root, `setup-${name}.json`, inputJson(endpoint));
        const result = run(["setup", "--input-file", file, "--json"]);
        assert.equal(result.status, 2, `${name}: expected refusal, got ${result.status} ${result.stdout}`);
        const all = `${result.stdout}\n${result.stderr}`;
        assert.ok(!all.includes("hunter2-secret") && !all.includes("sk-query-secret") && !all.includes("frag-secret"), `${name}: secret must never echo`);
        assert.equal(existsSync(join(agentDir, "setup-draft.json")), false, `${name}: refusal must write nothing`);
        assert.equal(existsSync(join(agentDir, "models.json")), false);
    }
});

test("setup without --input-file stays read-only and refuses --probe", (t) => {
    const { root, run, env } = fixture(t);
    const refused = run(["setup", "--probe", "--json"]);
    assert.equal(refused.status, 2);
    const readOnly = run(["setup", "--json"]);
    assert.equal(JSON.parse(readOnly.stdout).data.action, undefined);
    assert.equal(existsSync(join(env.EMBIT_CODING_AGENT_DIR!, "setup-draft.json")), false);
    assert.equal(existsSync(join(root, "state")), false, "read-only setup must not create state root");
});
