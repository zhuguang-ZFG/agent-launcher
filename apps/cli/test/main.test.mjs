// 端到端边界：退出码、stdout 单一 JSON、预览/提交与不可用回执（隔离状态目录）。

import test from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, writeFileSync, mkdirSync, rmSync, readFileSync, existsSync } from "node:fs";
import { createHash } from "node:crypto";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { main } from "../src/main.mjs";
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";

function collector() {
    const chunks = [];
    return { chunks, write(text) { chunks.push(String(text)); return true; }, get text() { return chunks.join(""); } };
}

function fixture(t) {
    const root = mkdtempSync(join(tmpdir(), "AgentLauncher-tests-cli-main-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const baseEnv = {
        ...process.env,
        CHIPDECK_CLI_STATE_DIR: join(root, "state"),
        CHIPDECK_CODING_AGENT_DIR: join(root, "agent"),
        CHIPDECK_SESSION_DIR: join(root, "sessions"),
        CHIPDECK_PI_BUNDLE: join(root, "missing", "cli.js"),
    };
    const run = async (argv, envOverrides = {}) => {
        const ctx = {
            env: { ...baseEnv, ...envOverrides },
            cwd: root,
            stdout: collector(),
            stderr: collector(),
            stdinIsTTY: false,
        };
        const exitCode = await main(argv, ctx);
        return { exitCode, stdout: ctx.stdout.text, stderr: ctx.stderr.text };
    };
    return { root, run };
}

function json(text) {
    return JSON.parse(text);
}

test("CLI26 help catalog and per-command help are Chinese and offline", async (t) => {
    const { run } = fixture(t);
    const catalog = await run(["--help"]);
    assert.equal(catalog.exitCode, 0);
    assert.match(catalog.stdout, /project\.open/);
    assert.match(catalog.stdout, /未实现/);
    const detail = await run(["help", "--command", "embedded.build"]);
    assert.equal(detail.exitCode, 0);
    assert.match(detail.stdout, /E18/);
    assert.match(detail.stdout, /--intent/);
    const missing = await run(["help", "--command", "nope"]);
    assert.equal(missing.exitCode, 2);
    assert.match(missing.stderr, /UnknownCommand/);
});

test("hardware.review bounds request reads and never creates state for reads", async (t) => {
    const { root, run } = fixture(t);
    const oversized = join(root, "oversized.json");
    writeFileSync(oversized, Buffer.alloc(256 * 1024 + 1, 0x20));
    const tooLarge = await run(["command", "hardware.review", "--request", oversized, "--json"]);
    assert.equal(tooLarge.exitCode, 2);
    assert.match(tooLarge.stderr, /256 KiB/);

    const absent = join(root, "absent-store");
    const request = join(root, "review-history.json");
    writeFileSync(request, JSON.stringify({
        storeDirectory: absent,
        authorityEpoch: 7,
        reviewer: { rootId: "root-1", principalIdentity: "dev" },
        operation: "history",
        sourceId: "source-1",
        edgeObjectId: "edge:VCC:U1:1",
    }));
    const history = await run(["command", "hardware.review", "--request", request, "--json"]);
    assert.equal(history.exitCode, 0);
    assert.deepEqual(json(history.stdout).data.assertions, []);
    assert.equal(existsSync(absent), false);
});

test("hardware.review refuses self-asserted decisions without a Host authority context", async (t) => {
    const { root, run } = fixture(t);
    const request = join(root, "review-decide.json");
    writeFileSync(request, JSON.stringify({
        storeDirectory: root,
        authorityEpoch: 7,
        reviewer: { rootId: "root-1", principalIdentity: "dev" },
        operation: "decide",
        sourceId: "source-1",
        edgeObjectId: "edge:VCC:U1:1",
        expectedAssertionRevision: 0,
        contextRevision: 1,
        state: "confirmed",
        decidedAt: "2026-12-13T00:00:00.000Z",
    }));
    const outcome = await run(["command", "hardware.review", "--request", request, "--json"]);
    assert.equal(outcome.exitCode, 3);
    assert.equal(json(outcome.stdout).error.code, "PermissionDenied");
    assert.match(outcome.stderr, /Host authority/);

    const withdrawal = join(root, "review-withdraw.json");
    writeFileSync(withdrawal, JSON.stringify({ ...json(readFileSync(request, "utf8")), operation: "withdraw", reason: "superseded" }));
    const denied = await run(["command", "hardware.review", "--request", withdrawal, "--json"]);
    assert.equal(denied.exitCode, 3);
    assert.equal(json(denied.stdout).error.code, "PermissionDenied");
    assert.equal(existsSync(join(root, "reviews.sqlite")), false);
});

test("CLI26 version and structured catalog", async (t) => {
    const { run } = fixture(t);
    const version = await run(["--version"]);
    assert.equal(version.exitCode, 0);
    assert.match(version.stdout, /^embit 0\.1\.0/);
    const help = await run(["command", "command.help", "--json"]);
    assert.equal(help.exitCode, 0);
    assert.equal(json(help.stdout).data.commands.length, 34);
});

test("CLI26 unknown and invalid commands fail with field guidance", async (t) => {
    const { run } = fixture(t);
    const unknown = await run(["command", "nope", "--json"]);
    assert.equal(unknown.exitCode, 2);
    assert.equal(json(unknown.stdout).error.code, "UnknownCommand");
    const badAction = await run(["command", "memory.manage", "--action", "bogus", "--json"]);
    assert.equal(badAction.exitCode, 2);
    assert.match(json(badAction.stdout).error.message, /未知动作/);
    const badFlag = await run(["command", "project.open", "--path", "x", "--unknown", "y", "--json"]);
    assert.equal(badFlag.exitCode, 2);
    assert.match(json(badFlag.stdout).error.message, /未知参数/);
});

test("CLI26 unavailable commands return typed CapabilityUnavailable with exit 4", async (t) => {
    const { run } = fixture(t);
    const result = await run(["command", "memory.manage", "--action", "search", "--query", "DMA", "--json"]);
    assert.equal(result.exitCode, 4);
    const receipt = json(result.stdout);
    assert.equal(receipt.state, "unavailable");
    assert.equal(receipt.error.code, "CapabilityUnavailable");
    assert.match(receipt.error.message, /记忆服务/);
    assert.match(result.stderr, /CapabilityUnavailable/);
});

test("CLI26 rule validation rejects conflicting flags before availability", async (t) => {
    const { run } = fixture(t);
    const exactlyOne = await run(["command", "task.status", "--json"]);
    assert.equal(exactlyOne.exitCode, 2);
    assert.match(json(exactlyOne.stdout).error.message, /二选一/);
    const partialGroup = await run(["command", "embedded.build", "--profile", "p", "--json"]);
    assert.equal(partialGroup.exitCode, 2);
    assert.match(json(partialGroup.stdout).error.message, /不完整/);
    const bothBranches = await run(["command", "embedded.build", "--profile", "p", "--configuration", "Debug", "--intent", "rebuild", "--input-file", "x.json", "--preview", "--json"]);
    assert.equal(bothBranches.exitCode, 2);
    assert.match(json(bothBranches.stdout).error.message, /互斥分支/);
    const planWithoutDigest = await run(["command", "memory.manage", "--action", "confirm", "--plan", "p1", "--preview", "--json"]);
    assert.equal(planWithoutDigest.exitCode, 2);
    assert.match(json(planWithoutDigest.stdout).error.message, /--digest/);
});

test("CLI27 project.open preview, execution, replay and stale digest", async (t) => {
    const { root, run } = fixture(t);
    const marker = join(root, "project");
    mkdirSync(marker);
    writeFileSync(join(marker, "package.json"), "{}", "utf-8");

    const withoutApproval = await run(["command", "project.open", "--path", marker, "--json"]);
    assert.equal(withoutApproval.exitCode, 3);
    assert.equal(json(withoutApproval.stdout).state, "approval-required");

    const previewed = await run(["command", "project.open", "--path", marker, "--preview", "--json"]);
    assert.equal(previewed.exitCode, 0);
    const preview = json(previewed.stdout);
    assert.equal(preview.kind, "CommandPreview");
    assert.match(preview.previewId, /^pv_/);
    assert.ok(preview.dto.candidates.some((candidate) => candidate.kind === "package.json"));

    const operationId = "123e4567-e89b-42d3-a456-426614174000";
    const executed = await run(["command", "project.open", "--preview-id", preview.previewId, "--preview-digest", preview.previewDigest, "--operation-id", operationId, "--json"]);
    assert.equal(executed.exitCode, 0);
    assert.equal(json(executed.stdout).state, "completed");
    assert.equal(json(executed.stdout).data.resumed, false);
    assert.match(executed.stderr, /提交恢复ID/);

    const replay = await run(["command", "project.open", "--preview-id", preview.previewId, "--preview-digest", preview.previewDigest, "--operation-id", operationId, "--json"]);
    assert.equal(replay.exitCode, 0);
    assert.equal(json(replay.stdout).data.resumed, true);

    const stale = await run(["command", "project.open", "--preview-id", preview.previewId, "--preview-digest", "sha256:bad", "--json"]);
    assert.equal(stale.exitCode, 2);
    assert.equal(json(stale.stdout).error.code, "PreviewStale");

    const withBusinessParam = await run(["command", "project.open", "--preview-id", preview.previewId, "--preview-digest", preview.previewDigest, "--path", marker, "--json"]);
    assert.equal(withBusinessParam.exitCode, 2);
    assert.match(json(withBusinessParam.stdout).error.message, /冻结/);

    const badPath = await run(["command", "project.open", "--path", join(root, "missing"), "--json"]);
    assert.equal(badPath.exitCode, 2);
});

test("CLI27 skills list/inspect/load use fixed versions from the isolated agent dir", async (t) => {
    const { root, run } = fixture(t);
    const skillsRoot = join(root, "agent", "skills", "embedded-review");
    mkdirSync(skillsRoot, { recursive: true });
    writeFileSync(join(skillsRoot, "SKILL.md"), "---\nname: embedded-review\ndescription: 嵌入式评审\ndescription2: x\n---\n正文\n", "utf-8");

    const list = await run(["command", "extension.skill", "--action", "list", "--json"]);
    assert.equal(list.exitCode, 0);
    const [skill] = json(list.stdout).data.skills;
    assert.equal(skill.id, "embedded-review");
    assert.match(skill.version, /^content-[0-9a-f]{12}$/);

    const missingVersion = await run(["command", "extension.skill", "--action", "inspect", "--id", "embedded-review", "--json"]);
    assert.equal(missingVersion.exitCode, 2);
    assert.match(json(missingVersion.stdout).error.message, /需要 --version/);

    const inspect = await run(["command", "extension.skill", "--action", "inspect", "--id", "embedded-review", "--version", skill.version, "--json"]);
    assert.equal(inspect.exitCode, 0);
    assert.equal(json(inspect.stdout).data.version, skill.version);

    const load = await run(["command", "extension.skill", "--action", "load", "--id", "embedded-review", "--version", skill.version, "--json"]);
    assert.equal(load.exitCode, 0);
    assert.match(json(load.stdout).data.content, /正文/);
    assert.match(json(load.stdout).data.note, /不授予脚本权限/);

    const mismatched = await run(["command", "extension.skill", "--action", "load", "--id", "embedded-review", "--version", "9.9.9", "--json"]);
    assert.equal(mismatched.exitCode, 2);
});

test("CLI27 bundled skills are visible and integrity-checked from the runtime manifest", async (t) => {
    const { root, run } = fixture(t);
    const runtime = join(root, "runtime");
    const bundledDir = join(runtime, "skills", "bundled-demo");
    mkdirSync(bundledDir, { recursive: true });
    const skillFile = join(bundledDir, "SKILL.md");
    const text = "---\nname: bundled-demo\ndescription: 随包演示\n---\n随包正文\n";
    writeFileSync(skillFile, text, "utf-8");
    const bytes = readFileSync(skillFile);
    const sha256 = createHash("sha256").update(bytes).digest("hex");
    writeFileSync(join(runtime, "skills", "manifest.json"), JSON.stringify({
        skills: [{ id: "chipdeck.bundled-demo", name: "bundled-demo", title: "随包演示", version: "1.0.0-design", path: "bundled-demo/SKILL.md", sha256, bytes: bytes.byteLength }],
    }), "utf-8");
    const env = { EMBIT_CLI_RUNTIME_ROOT: runtime };

    const list = await run(["command", "extension.skill", "--action", "list", "--json"], env);
    assert.equal(list.exitCode, 0);
    const data = json(list.stdout).data;
    assert.equal(data.bundledRoot, join(runtime, "skills"));
    const skill = data.skills.find((entry) => entry.id === "chipdeck.bundled-demo");
    assert.equal(skill.source, "bundled");
    assert.equal(skill.version, "1.0.0-design");

    const inspect = await run(["command", "extension.skill", "--action", "inspect", "--id", "chipdeck.bundled-demo", "--version", "1.0.0-design", "--json"], env);
    assert.equal(inspect.exitCode, 0);
    assert.equal(json(inspect.stdout).data.description, "随包演示");

    const load = await run(["command", "extension.skill", "--action", "load", "--id", "chipdeck.bundled-demo", "--version", "1.0.0-design", "--json"], env);
    assert.equal(load.exitCode, 0);
    assert.match(json(load.stdout).data.content, /随包正文/);

    writeFileSync(skillFile, `${text}篡改`, "utf-8");
    const tampered = await run(["command", "extension.skill", "--action", "load", "--id", "chipdeck.bundled-demo", "--version", "1.0.0-design", "--json"], env);
    assert.equal(tampered.exitCode, 4);
    assert.equal(json(tampered.stdout).error.code, "CapabilityUnsupported");
    assert.match(json(tampered.stdout).error.message, /与清单不一致/);
});

test("CLI27 plugins list/inspect read Pi settings without executing toggles", async (t) => {
    const { root, run } = fixture(t);
    mkdirSync(join(root, "agent"), { recursive: true });
    writeFileSync(join(root, "agent", "settings.json"), JSON.stringify({ packages: ["pkg-a", { source: "pkg-b", extensions: [] }] }), "utf-8");

    const list = await run(["command", "extension.plugin", "--action", "list", "--json"]);
    assert.equal(list.exitCode, 0);
    assert.deepEqual(json(list.stdout).data.packages.map((entry) => [entry.source, entry.scope, entry.filtered]),
        [["pkg-a", "user", false], ["pkg-b", "user", true]]);

    const inspect = await run(["command", "extension.plugin", "--action", "inspect", "--id", "pkg-a", "--json"]);
    assert.equal(inspect.exitCode, 0);
    assert.equal(json(inspect.stdout).data.entries[0].manifest, null);

    const toggle = await run(["command", "extension.plugin", "--action", "disable", "--id", "pkg-a", "--scope", "project", "--json"]);
    assert.equal(toggle.exitCode, 4);
    assert.equal(json(toggle.stdout).error.code, "CapabilityUnavailable");
});

test("CLI27 session.resume checks the exact session and never guesses", async (t) => {
    const { root, run } = fixture(t);
    const sessionDir = join(root, "sessions", "--path--");
    mkdirSync(sessionDir, { recursive: true });
    const header = { type: "session", version: 3, id: "abc", cwd: root };
    writeFileSync(join(sessionDir, "2026-01-01T00-00-00-000Z_abc.jsonl"), `${JSON.stringify(header)}\n`, "utf-8");

    const found = await run(["command", "session.resume", "--session", "abc", "--json"]);
    assert.equal(found.exitCode, 0);
    assert.equal(json(found.stdout).data.cwdExists, true);
    assert.match(json(found.stdout).data.note, /不重放/);

    const missing = await run(["command", "session.resume", "--session", "other", "--json"]);
    assert.equal(missing.exitCode, 2);
    assert.match(json(missing.stdout).error.message, /不存在/);
});

test("CLI27 pi-backed commands fail closed when the runtime is missing", async (t) => {
    const { run } = fixture(t);
    const mcp = await run(["command", "extension.mcp", "--action", "list", "--json"]);
    assert.equal(mcp.exitCode, 4);
    assert.match(json(mcp.stdout).error.message, /Pi 运行时未构建/);
    const status = await run(["command", "extension.mcp", "--action", "status", "--server", "x", "--json"]);
    assert.equal(status.exitCode, 4);
    assert.match(json(status.stdout).error.message, /受管连接/);
    const passthrough = await run(["--print", "hi"]);
    assert.equal(passthrough.exitCode, 4);
    const agentStatus = await run(["agent", "status", "--operation", "123e4567-e89b-42d3-a456-426614174000"]);
    assert.equal(agentStatus.exitCode, 5);
    assert.match(agentStatus.stderr, /没有操作|权威记录/);
    const invalidStatus = await run(["agent", "status", "--operation", "x"]);
    assert.equal(invalidStatus.exitCode, 2);
});

test("CLI27 task status resolves the stable task id without guessing", async (t) => {
    const { root, run } = fixture(t);
    const operationId = "123e4567-e89b-42d3-a456-426614174000";
    const taskId = "223e4567-e89b-42d3-a456-426614174000";
    const directory = join(root, "state", "CliState", "tasks");
    mkdirSync(directory, { recursive: true });
    writeFileSync(join(directory, `${operationId}.json`), `${JSON.stringify({
        schemaVersion: 1, operationId, taskId, state: "succeeded",
        createdAt: "2026-01-01T00:00:00.000Z", updatedAt: "2026-01-01T00:00:01.000Z",
        startedAt: "2026-01-01T00:00:00.000Z", finishedAt: "2026-01-01T00:00:01.000Z",
        workerPid: null, workerStartedAt: null, cancelRequestedAt: null, cancelOperationId: null,
        commandId: "agent.run", promptDigest: `sha256:${"0".repeat(64)}`,
    }, null, 2)}\n`, "utf-8");

    const byTask = await run(["agent", "status", "--task", taskId, "--json"]);
    assert.equal(byTask.exitCode, 0, byTask.stderr);
    const receipt = json(byTask.stdout);
    assert.equal(receipt.commandId, "task.status");
    assert.equal(receipt.operationId, operationId);
    assert.equal(receipt.data.taskId, taskId);
    assert.equal(receipt.data.recordState, "completed");

    const viaCommand = await run(["command", "task.status", "--task", taskId, "--json"]);
    assert.equal(viaCommand.exitCode, 0, viaCommand.stderr);
    assert.equal(json(viaCommand.stdout).data.taskId, taskId);

    const byOperation = await run(["agent", "status", "--operation", operationId, "--json"]);
    assert.equal(byOperation.exitCode, 0, byOperation.stderr);
    assert.equal(json(byOperation.stdout).data.taskId, taskId);

    const unknownTask = await run(["agent", "status", "--task", "323e4567-e89b-42d3-a456-426614174000", "--json"]);
    assert.equal(unknownTask.exitCode, 5);
    assert.equal(json(unknownTask.stdout).error.code, "ResultUnknown");

    const conflict = await run(["agent", "status", "--operation", operationId, "--task", taskId]);
    assert.equal(conflict.exitCode, 2);
    const invalid = await run(["agent", "status", "--task", "x"]);
    assert.equal(invalid.exitCode, 2);
});

test("CLI27 doctor reports missing runtime and passes with an assembled bundle", async (t) => {
    const { root, run } = fixture(t);
    const missing = await run(["doctor", "--json"]);
    assert.equal(missing.exitCode, 4);
    const checks = json(missing.stdout).data.checks;
    assert.equal(checks.find((check) => check.name === "pi-runtime").ok, false);

    const bundleDir = join(root, "dist", "bundle");
    mkdirSync(bundleDir, { recursive: true });
    const bundle = join(bundleDir, "cli.js");
    writeFileSync(bundle, "", "utf-8");
    const ready = await run(["doctor", "--json"], { CHIPDECK_PI_BUNDLE: bundle });
    assert.equal(ready.exitCode, 0, ready.stderr);
});


test("CLI27 doctor reports tampered or missing bundled skills in a packaged runtime", async (t) => {
    const { root, run } = fixture(t);
    const bundle = join(root, "dist", "bundle", "cli.js");
    mkdirSync(join(root, "dist", "bundle"), { recursive: true });
    writeFileSync(bundle, "", "utf-8");
    const runtime = join(root, "runtime");
    mkdirSync(join(runtime, "skills", "demo"), { recursive: true });
    writeFileSync(join(runtime, "product.json"), "{}", "utf-8");
    const skillFile = join(runtime, "skills", "demo", "SKILL.md");
    writeFileSync(skillFile, "正文", "utf-8");
    const manifest = join(runtime, "skills", "manifest.json");
    writeFileSync(manifest, JSON.stringify({
        skills: [{ id: "demo", name: "demo", version: "1.0.0", path: "demo/SKILL.md", sha256: "0".repeat(64), bytes: 6 }],
    }), "utf-8");
    const env = { CHIPDECK_PI_BUNDLE: bundle, EMBIT_CLI_RUNTIME_ROOT: runtime };

    const tampered = await run(["doctor", "--json"], env);
    assert.equal(tampered.exitCode, 4);
    const tamperedCheck = json(tampered.stdout).data.checks.find((check) => check.name === "bundled-skills");
    assert.equal(tamperedCheck.ok, false);
    assert.match(tamperedCheck.detail, /demo\[manifest-mismatch\]/);

    rmSync(manifest);
    const missing = await run(["doctor", "--json"], env);
    assert.equal(missing.exitCode, 4);
    const missingCheck = json(missing.stdout).data.checks.find((check) => check.name === "bundled-skills");
    assert.equal(missingCheck.ok, false);
    assert.match(missingCheck.detail, /缺少随包技能清单/);
});

test("CLI Embit and legacy package bin aliases run the same offline entry", () => {
    const manifest = JSON.parse(readFileSync(new URL("../package.json", import.meta.url), "utf8"));
    const outputs = [];
    for (const name of ["embit", "chipdeck"]) {
        assert.equal(typeof manifest.bin[name], "string");
        const entry = fileURLToPath(new URL("../" + manifest.bin[name], import.meta.url));
        const result = spawnSync(process.execPath, [entry, "--version"], { encoding: "utf8" });
        assert.equal(result.status, 0, result.stderr);
        assert.match(result.stdout, /^embit 0\.1\.0/);
        assert.equal(result.stderr, "");
        outputs.push(result.stdout);
    }
    assert.equal(outputs[0], outputs[1]);
    assert.equal(manifest.piConfig.configDir, ".embit");
});

const modelRef = (suffix) => ({
    id: `00000000-0000-4000-8000-${String(suffix).padStart(12, "0")}`,
    version: "1",
    digest: "a".repeat(64),
});

function modelDraftRequest() {
    return {
        expectedRevision: 0,
        provider: {
            displayName: "本地协议夹具",
            protocol: "openai-chat",
            endpointBase: "http://127.0.0.1:9/v1",
            adapterRef: modelRef(1),
            accountIdentityRef: modelRef(2),
            networkProfileRef: modelRef(3),
        },
        model: {
            alias: "主模型",
            requestModelId: "fixture-model",
            version: { kind: "moving-alias" },
            catalogSnapshotRef: modelRef(4),
            capabilityRef: modelRef(5),
            tokenizerRef: modelRef(6),
        },
        parameters: {
            schemaRef: modelRef(7),
            clientContextLimit: { mode: "inherit" },
            maxOutputTokens: { mode: "explicit", value: 2048 },
            reasoning: { mode: "omit" },
            temperature: { mode: "explicit", value: 0.2 },
            topP: { mode: "inherit" },
            stream: { mode: "explicit", value: true },
            toolChoice: { mode: "omit" },
            parallelToolCalls: { mode: "inherit" },
            inputModalities: { mode: "explicit", value: ["text"] },
            seed: { mode: "omit" },
            adapterOptions: { responseFormat: { mode: "explicit", value: "text" } },
        },
    };
}

test("CLI model.manage exposes local list/inspect/validate and keeps writes unavailable", async (t) => {
    const { root, run } = fixture(t);
    const empty = await run(["command", "model.manage", "--action", "list", "--json"]);
    assert.equal(empty.exitCode, 0, empty.stderr);
    const listed = json(empty.stdout);
    assert.equal(listed.commandId, "model.manage");
    assert.deepEqual(listed.data.items, []);
    assert.match(listed.data.directory, /ModelConfiguration$/);
    assert.equal(existsSync(join(root, "state", "ModelConfiguration", "model-configuration.json")), false);
    assert.equal(existsSync(join(root, "state", "ModelConfiguration")), false, "只读查询不得创建状态目录");

    const inputFile = join(root, "draft.json");
    writeFileSync(inputFile, JSON.stringify({
        schemaVersion: 1,
        requestType: "ModelConfigurationDraftRequest",
        request: modelDraftRequest(),
    }), "utf8");
    const validated = await run(["command", "model.manage", "--action", "validate", "--input-file", inputFile, "--json"]);
    assert.equal(validated.exitCode, 0, validated.stderr);
    const result = json(validated.stdout);
    assert.equal(result.data.validation.ok, true);
    assert.match(result.data.validation.executionSubject, /^[0-9a-f]{64}$/u);
    assert.match(result.data.note, /不代表模型可用/);
    assert.equal(existsSync(join(root, "state", "ModelConfiguration")), false, "校验不得创建状态目录");

    const { ModelConfigurationStore } = await import("../../../packages/model-router/src/config/store.ts");
    const store = new ModelConfigurationStore({ directory: join(root, "state", "ModelConfiguration") });
    const seeded = store.saveDraft(modelDraftRequest());
    store.recordCapability({
        configurationId: seeded.id,
        executionSubject: seeded.executionSubject,
        features: {
            text: {
                support: "supported",
                declaredEvidenceRefs: [],
                measuredEvidenceRefs: [modelRef(8)],
                reportedEvidenceRefs: [],
                testedAt: "2024-01-01T00:00:00.000Z",
                expiresAt: "2099-01-01T00:00:00.000Z",
            },
        },
        inputModalities: ["text"],
        outputModalities: ["text"],
    });
    const populated = await run(["command", "model.manage", "--action", "list", "--json"]);
    assert.equal(populated.exitCode, 0, populated.stderr);
    assert.equal(json(populated.stdout).data.items[0].id, seeded.id);
    const inspected = await run(["command", "model.manage", "--action", "inspect", "--id", seeded.id, "--json"]);
    assert.equal(inspected.exitCode, 0, inspected.stderr);
    const inspectedData = json(inspected.stdout).data;
    assert.equal(inspectedData.revision.digest, seeded.digest);
    assert.equal(inspectedData.capabilities[0].feature, "text");
    assert.equal(inspectedData.capabilities[0].measured, true);
    assert.equal(inspectedData.requestCapabilities.text, "supported");

    const changeFile = join(root, "change.json");
    writeFileSync(changeFile, JSON.stringify({
        schemaVersion: 1,
        requestType: "ModelConfigurationChangeRequest",
        request: { action: "save-draft" },
    }), "utf8");
    const write = await run(["command", "model.manage", "--action", "draft", "--input-file", changeFile, "--json"]);
    assert.equal(write.exitCode, 4);
    assert.match(write.stderr, /CapabilityUnavailable/);

    const missing = await run(["command", "model.manage", "--action", "inspect", "--id", "00000000-0000-4000-8000-000000000999", "--json"]);
    assert.equal(missing.exitCode, 2);
    assert.match(missing.stderr, /Unknown model configuration/);
});
