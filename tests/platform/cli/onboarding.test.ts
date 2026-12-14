// F11 轮 A：裸 TTY 首页与 setup 编排只消费现有服务事实；发现入口只读；会话控制参数同版帮助、互斥与范围。
// TTY 分支用注入 ctx；重定向分支走真实子进程。真实终端的中文/多行/IME 仍属未验证项（轮 B 开放）。

import assert from "node:assert/strict";
import test from "node:test";
import { existsSync, mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { fixture, runInProcess } from "./harness.ts";

type Receipt = { data: { setup: Array<{ id: string; state: string; detail: string }>; discovery: string[]; interactive: boolean; projects?: unknown[]; sessions?: unknown[]; root?: string } };

function setupStep(receipt: Receipt, id: string) {
    const step = receipt.data.setup.find((item) => item.id === id);
    assert.ok(step, `missing setup step ${id}`);
    return step;
}

test("AP25.02 bare TTY home renders setup facts and never fakes first-run readiness", async (t) => {
    const { root, env } = fixture(t);

    const tty = await runInProcess(env, root, [], { stdinIsTTY: true });
    assert.equal(tty.status, 0);
    assert.match(tty.stdout, /首次使用/);
    assert.match(tty.stdout, /\[缺项\] credentials：.*S02\/S04/);
    assert.doesNotMatch(tty.stdout, /\[就绪\] credentials/);
    assert.match(tty.stdout, /embit project list/);
    assert.match(tty.stdout, /embit agent sessions/);

    const jsonHome = await runInProcess(env, root, ["--json"], { stdinIsTTY: true });
    assert.equal(jsonHome.status, 0);
    const receipt = JSON.parse(jsonHome.stdout) as Receipt;
    assert.equal(receipt.data.interactive, true);
    assert.deepEqual(receipt.data.discovery, ["embit project list", "embit agent sessions"]);
    assert.equal(setupStep(receipt, "runtime").state, "missing");
    assert.equal(setupStep(receipt, "state").state, "missing");
    const modelConfig = setupStep(receipt, "model-config");
    assert.equal(modelConfig.state, "missing");
    assert.match(modelConfig.detail, /未绑定/);
    assert.match(modelConfig.detail, /setup --input-file/);
    assert.match(modelConfig.detail, /S02\/S04/);
    const credentials = setupStep(receipt, "credentials");
    assert.equal(credentials.state, "missing");
    assert.match(credentials.detail, /S02\/S04/);
    assert.match(credentials.detail, /不冒充首配已可用/);
});

test("AP25.02 redirected home keeps one JSON document and setup never creates the state root", (t) => {
    const { root, run } = fixture(t);
    const home = run(["--json"]);
    assert.equal(home.status, 0);
    const receipt = JSON.parse(home.stdout) as Receipt;
    assert.equal(receipt.data.interactive, false);
    assert.equal(existsSync(join(root, "state")), false);

    const text = run([]);
    assert.equal(text.status, 0);
    assert.match(text.stdout, /非交互终端不会等待输入/);
});

test("AP22.01 --data-root selects the state root and rejects relative paths and files", (t) => {
    const { root, run } = fixture(t);
    const alt = join(root, "alt-state");
    const home = run(["--json", "--data-root", alt]);
    assert.equal(home.status, 0);
    assert.match(setupStep(JSON.parse(home.stdout) as Receipt, "state").detail, /alt-state/);
    assert.equal(existsSync(alt), false, "home must stay read-only for an unwritten state root");

    const relative = run(["--json", "--data-root", "relative-dir"]);
    assert.equal(relative.status, 2);
    assert.match(relative.stdout, /--data-root 必须是绝对路径/);

    const file = join(root, "as-file");
    writeFileSync(file, "x");
    const notDirectory = run(["--json", "--data-root", file]);
    assert.equal(notDirectory.status, 2);
    assert.match(notDirectory.stdout, /--data-root 必须是目录/);
});

test("AP22.01 project list and agent sessions are read-only discovery", (t) => {
    const { root, run } = fixture(t);
    const empty = run(["project", "list", "--json"]);
    assert.equal(empty.status, 0);
    assert.deepEqual((JSON.parse(empty.stdout) as Receipt).data.projects, []);
    assert.match(run(["project", "list"]).stdout, /没有已记录的工程关联/);

    const marker = join(root, "project");
    mkdirSync(marker);
    writeFileSync(join(marker, "package.json"), "{}");
    const preview = JSON.parse(run(["command", "project.open", "--path", marker, "--preview", "--json"]).stdout);
    const executed = run(["command", "project.open", "--preview-id", preview.previewId,
        "--preview-digest", preview.previewDigest, "--operation-id", "123e4567-e89b-42d3-a456-426614174000", "--json"]);
    assert.equal(executed.status, 0);
    const listed = JSON.parse(run(["project", "list", "--json"]).stdout);
    assert.equal(listed.data.projects.length, 1);
    assert.equal(listed.data.projects[0].projectId, preview.dto.projectId);
    assert.match(listed.data.projects[0].path, /project$/i);
    // Project identity is a deterministic UUID (Host session contract requires Uuid),
    // and a legacy prj_<hash> association for the same path migrates instead of duplicating.
    assert.match(listed.data.projects[0].projectId, /^[0-9a-f]{8}-[0-9a-f]{4}-5[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
    writeFileSync(preview.dto.associationFile, JSON.stringify({
        schemaVersion: 1,
        projects: [{ projectId: "prj_0123456789abcdef", path: preview.dto.path, name: "project", candidates: [], operationId: "legacy", openedAt: "2026-01-01T00:00:00.000Z" }],
    }));
    const reopened = JSON.parse(run(["command", "project.open", "--path", marker, "--preview", "--json"]).stdout);
    assert.equal(reopened.dto.projectId, preview.dto.projectId);
    const reExecuted = run(["command", "project.open", "--preview-id", reopened.previewId,
        "--preview-digest", reopened.previewDigest, "--operation-id", "123e4567-e89b-42d3-a456-426614174001", "--json"]);
    assert.equal(reExecuted.status, 0);
    const relisted = JSON.parse(run(["project", "list", "--json"]).stdout);
    assert.equal(relisted.data.projects.length, 1);
    assert.equal(relisted.data.projects[0].projectId, preview.dto.projectId);

    const sessionDir = join(root, "sessions", "2026-01-01");
    mkdirSync(sessionDir, { recursive: true });
    writeFileSync(join(sessionDir, "2026-01-01T00-00-00-000Z_abc.jsonl"),
        `${JSON.stringify({ type: "session", version: 3, id: "abc", cwd: root })}\n`);
    const sessions = JSON.parse(run(["agent", "sessions", "--json"]).stdout);
    assert.equal(sessions.data.exists, true);
    assert.equal(sessions.data.sessions[0].sessionId, "abc");
    assert.equal(sessions.data.sessions[0].cwdExists, true);
    const absent = run(["agent", "sessions"], { env: { EMBIT_SESSION_DIR: join(root, "absent-sessions") } });
    assert.equal(absent.status, 0);
    assert.match(absent.stdout, /没有会话存储/);

    assert.equal(run(["project", "list", "--extra"]).status, 2);
    assert.equal(run(["agent", "sessions", "--extra"]).status, 2);
    assert.equal(run(["project", "open"]).status, 2);
});

test("AP25.02 session control flags ship same-version help, ranges and refuse undelivered services", async (t) => {
    const { root, env, run } = fixture(t);
    for (const argv of [["help"], ["help", "--command", "project.open"]]) {
        const help = run(argv);
        assert.equal(help.status, 0);
        assert.match(help.stdout, /--data-root/);
        assert.match(help.stdout, /--credential-stdin/);
        assert.match(help.stdout, /--wait-timeout/);
        assert.match(help.stdout, /1–86400/);
        assert.match(help.stdout, /CapabilityUnavailable/);
    }

    for (const value of ["0", "86401", "5s"]) {
        const rejected = run(["--wait-timeout", value]);
        assert.equal(rejected.status, 2, `--wait-timeout ${value} must be rejected`);
        assert.match(rejected.stderr, /1–86400/);
    }
    const timeout = run(["--wait-timeout", "30"]);
    assert.equal(timeout.status, 2);
    assert.match(timeout.stderr, /agent run/);
    assert.match(timeout.stderr, /不接受/);

    const mutual = run(["--credential-stdin", "agent", "run", "--input-file", join(root, "prompt.txt")]);
    assert.equal(mutual.status, 2);
    assert.match(mutual.stderr, /互斥/);

    const secret = "s3cret-do-not-echo";
    const credential = run(["--credential-stdin", "agent", "run"], { input: secret });
    assert.equal(credential.status, 4);
    assert.match(credential.stderr, /凭据 handler/);
    assert.equal(credential.stdout.includes(secret), false);
    assert.equal(credential.stderr.includes(secret), false);

    const ttyCredential = await runInProcess(env, root, ["--credential-stdin", "agent", "run"], { stdinIsTTY: true });
    assert.equal(ttyCredential.status, 2);
    assert.match(ttyCredential.stderr, /终端直连会回显/);
});

test("AP25.02 setup verb reports missing first-run facts read-only and never prints secrets", async (t) => {
    const { root, env, run } = fixture(t);

    const jsonSetup = run(["setup", "--json"]);
    assert.equal(jsonSetup.status, 4);
    const receipt = JSON.parse(jsonSetup.stdout) as Receipt & { commandId: string; kind: string; state: string };
    assert.equal(receipt.commandId, "setup");
    assert.equal(receipt.kind, "QueryResult");
    assert.equal(receipt.state, "unavailable");
    assert.deepEqual(receipt.data.setup.map((step) => step.id), ["runtime", "state", "project-registry", "sessions", "model-config", "credentials"]);

    const runtime = setupStep(receipt, "runtime");
    const state = setupStep(receipt, "state");
    const credentials = setupStep(receipt, "credentials");
    const modelConfig = setupStep(receipt, "model-config");
    assert.equal(runtime.state, "missing");
    assert.equal(state.state, "missing");
    assert.equal(credentials.state, "missing");
    assert.equal(modelConfig.state, "missing");
    assert.match(modelConfig.detail, /未绑定/);
    assert.match(credentials.detail, /S02\/S04/);
    assert.match(credentials.detail, /不接收凭据|不冒充首配已可用/);

    const secretLike = /(sk-[A-Za-z0-9]{8,}|AIza[0-9A-Za-z\-_]{10,}|ghp_[A-Za-z0-9]{10,}|-----BEGIN [A-Z ]*PRIVATE KEY-----|api[_-]?key|password|secret\s*:)/i;
    assert.doesNotMatch(jsonSetup.stdout, secretLike);
    assert.doesNotMatch(jsonSetup.stderr, secretLike);
    assert.equal(existsSync(join(root, "state")), false, "setup must not create state root");

    const human = run(["setup"]);
    assert.equal(human.status, 4);
    assert.match(human.stdout, /Embit 首次使用 setup/);
    for (const id of ["runtime", "state", "project-registry", "sessions", "model-config", "credentials"]) {
        assert.match(human.stdout, new RegExp(`\\b${id}\\b`));
    }
    assert.match(human.stdout, /缺项步骤尚未就绪/);
    assert.match(human.stdout, /凭据 handler（S02\/S04）未交接/);
    assert.doesNotMatch(human.stdout, secretLike);

    const bad = run(["setup", "--extra"]);
    assert.equal(bad.status, 2);
    assert.match(bad.stderr, /setup 不接受参数/);

    // In-process TTY surface also works (same command path).
    const tty = await runInProcess(env, root, ["setup"], { stdinIsTTY: true });
    assert.equal(tty.status, 4);
    assert.match(tty.stdout, /\[缺项\] credentials：/);
});
