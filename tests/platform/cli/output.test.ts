// F11 轮 B：stdout 只输出一份 JSON、stderr 只放脱敏诊断、退出码按公共契约（0/1/2/3/4/5）。
// 所有断言都通过真实 CLI 子进程读出。

import assert from "node:assert/strict";
import test from "node:test";
import { mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { fixture } from "./harness.ts";

type Receipt = {
    schemaVersion: number; kind: string; commandId: string; state: string;
    error?: { code: string; message: string; hint: string };
    data?: Record<string, unknown>;
};

function singleJson(stdout: string): Receipt {
    const trimmed = stdout.trim();
    assert.ok(trimmed.startsWith("{") && trimmed.endsWith("}"), `stdout is not a single JSON document: ${trimmed.slice(0, 120)}`);
    const parsed = JSON.parse(trimmed) as Receipt;
    assert.equal(parsed.schemaVersion, 1);
    return parsed;
}

test("AP22.02 JSON queries emit one receipt on stdout with diagnostics kept on stderr", (t) => {
    const { root, run, fakeBundle } = fixture(t);

    const home = run(["--json"]);
    assert.equal(home.status, 0);
    assert.equal(singleJson(home.stdout).commandId, "home");

    const projects = run(["project", "list", "--json"]);
    assert.equal(projects.status, 0);
    assert.equal(singleJson(projects.stdout).commandId, "project.list");

    const sessions = run(["agent", "sessions", "--json"]);
    assert.equal(sessions.status, 0);
    assert.equal(singleJson(sessions.stdout).commandId, "agent.sessions");

    const help = run(["command", "command.help", "--json"]);
    assert.equal(help.status, 0);
    assert.equal((singleJson(help.stdout).data as { commands: unknown[] }).commands.length, 32);

    const doctor = run(["doctor", "--json"]);
    assert.equal(doctor.status, 4);
    assert.equal(singleJson(doctor.stdout).state, "unavailable");

    const prompt = join(root, "prompt.txt");
    writeFileSync(prompt, "检查看门狗复位路径");
    const agent = run(["agent", "run", "--input-file", prompt, "--json"], { env: { EMBIT_PI_BUNDLE: fakeBundle() } });
    assert.equal(agent.status, 0);
    const agentReceipt = singleJson(agent.stdout);
    assert.equal(agentReceipt.kind, "OperationReceipt");
    assert.equal(agentReceipt.state, "completed");
    assert.match(agent.stderr, /pi-run-output/);
    assert.match(agent.stderr, /提交恢复ID/);
});

test("AP22.02 exit codes follow the shared contract for success, approval, invalid and unavailable", (t) => {
    const { root, run, fakeBundle } = fixture(t);

    assert.equal(run(["--version"]).status, 0);

    const unknown = run(["command", "no.such", "--json"]);
    assert.equal(unknown.status, 2);
    assert.equal(singleJson(unknown.stdout).error!.code, "UnknownCommand");

    // 裸别名曾落进 Pi 透传：把 "list" 当提示词发出一笔真实模型请求。
    for (const argv of [["mcp", "list"], ["memory", "list"]]) {
        const misrouted = run(argv);
        assert.equal(misrouted.status, 2, `${argv.join(" ")}: ${misrouted.stdout}`);
        assert.match(misrouted.stderr, /命令别名/u);
    }

    const marker = join(root, "project");
    mkdirSync(marker, { recursive: true });
    writeFileSync(join(marker, "package.json"), "{}");
    const approval = run(["command", "project.open", "--path", marker, "--json"]);
    assert.equal(approval.status, 3);
    const approvalReceipt = singleJson(approval.stdout);
    assert.equal(approvalReceipt.kind, "CommandPreview");
    assert.equal(approvalReceipt.state, "approval-required");

    const unavailable = run(["--print", "hi", "--json"]);
    assert.equal(unavailable.status, 4);
    assert.equal(singleJson(unavailable.stdout).error!.code, "CapabilityUnavailable");

    const prompt = join(root, "prompt.txt");
    writeFileSync(prompt, "提示");
    const failed = run(["agent", "run", "--input-file", prompt, "--json"], { env: { EMBIT_PI_BUNDLE: fakeBundle({ exit: 7 }) } });
    assert.equal(failed.status, 1);
    assert.equal(singleJson(failed.stdout).error!.code, "OperationFailed");
});

test("AP22.02 human mode prints guidance lines instead of receipts", (t) => {
    const { run } = fixture(t);
    const projects = run(["project", "list"]);
    assert.equal(projects.status, 0);
    assert.match(projects.stdout, /没有已记录的工程关联/);
    assert.equal(projects.stdout.trim().startsWith("{"), false);
    const home = run([]);
    assert.equal(home.status, 0);
    assert.match(home.stdout, /Embit .* 嵌入式工作台首页/);
});
