// F11 轮 B：单次 UTF-8 输入边界、文本与 typed JSON 区别、冻结提交/响应丢失恢复、零重放与零副作用计数。
// 断管用“已冻结但无权威终态”的提交复现；真实 Ctrl+C 取消仍依赖持久任务服务（开放项）。

import assert from "node:assert/strict";
import test from "node:test";
import { writeFileSync } from "node:fs";
import { join } from "node:path";
import { fixture } from "./harness.ts";

function receiptOf(stdout: string) {
    return JSON.parse(stdout) as { error?: { code: string; message: string }; state?: string; data?: Record<string, unknown> };
}

test("AP25.02 prompt input rejects BOM, invalid UTF-8, oversize, empty and missing files without running", (t) => {
    const { root, run, fakeBundle, sideEffects } = fixture(t);
    const bundle = fakeBundle();
    const agent = ["agent", "run", "--json"];

    const bom = join(root, "bom.txt");
    writeFileSync(bom, "\uFEFF提示");
    const bomResult = run([...agent, "--input-file", bom], { env: { CHIPDECK_PI_BUNDLE: bundle } });
    assert.equal(bomResult.status, 2);
    assert.match(receiptOf(bomResult.stdout).error!.message, /BOM/);

    const illegal = join(root, "illegal.txt");
    writeFileSync(illegal, Buffer.from([0xc3, 0x28, 0x0a]));
    const illegalResult = run([...agent, "--input-file", illegal], { env: { CHIPDECK_PI_BUNDLE: bundle } });
    assert.equal(illegalResult.status, 2);
    assert.match(receiptOf(illegalResult.stdout).error!.message, /UTF-8/);

    const oversize = join(root, "oversize.txt");
    writeFileSync(oversize, Buffer.alloc(1024 * 1024 + 1, 0x61));
    const oversizeResult = run([...agent, "--input-file", oversize], { env: { CHIPDECK_PI_BUNDLE: bundle } });
    assert.equal(oversizeResult.status, 2);
    assert.match(receiptOf(oversizeResult.stdout).error!.message, /1048576/);

    const empty = run(agent, { input: "", env: { CHIPDECK_PI_BUNDLE: bundle } });
    assert.equal(empty.status, 2);
    assert.match(receiptOf(empty.stdout).error!.message, /提示为空/);

    const blank = join(root, "blank.txt");
    writeFileSync(blank, "  \r\n\t");
    const blankResult = run([...agent, "--input-file", blank], { env: { CHIPDECK_PI_BUNDLE: bundle } });
    assert.equal(blankResult.status, 2);
    assert.match(receiptOf(blankResult.stdout).error!.message, /提示为空/);

    const missing = run([...agent, "--input-file", join(root, "absent.txt")], { env: { CHIPDECK_PI_BUNDLE: bundle } });
    assert.equal(missing.status, 2);
    assert.match(receiptOf(missing.stdout).error!.message, /不可读/);

    const missingValue = run(["agent", "run", "--input-file"], { env: { CHIPDECK_PI_BUNDLE: bundle } });
    assert.equal(missingValue.status, 2);
    assert.match(missingValue.stderr, /缺少值/);

    assert.deepEqual(sideEffects(), [], "no Pi run may start for rejected input");
});

test("AP25.02 agent run treats input files as text while command input files stay typed JSON", (t) => {
    const { root, run, fakeBundle, sideEffects } = fixture(t);
    const bundle = fakeBundle();
    const typed = join(root, "typed.json");
    writeFileSync(typed, JSON.stringify({ schemaVersion: 1, requestType: "SystemBuildRequest", request: {} }));

    const text = run(["agent", "run", "--input-file", typed, "--json"], { env: { CHIPDECK_PI_BUNDLE: bundle } });
    assert.equal(text.status, 0);
    const effects = sideEffects();
    assert.equal(effects.length, 1);
    assert.equal(effects[0].argv[0], "--print");
    assert.equal(effects[0].argv[1], JSON.stringify({ schemaVersion: 1, requestType: "SystemBuildRequest", request: {} }));

    const plain = join(root, "plain.txt");
    writeFileSync(plain, "不是 JSON 的正文");
    const typedPath = run(["command", "model.manage", "--action", "draft", "--input-file", plain, "--preview", "--json"]);
    assert.equal(typedPath.status, 2);
    assert.match(receiptOf(typedPath.stdout).error!.message, /不是合法 UTF-8 JSON/);
});

test("AP25.02 stdin prompts are read once, and detach or invalid operation ids never start a run", (t) => {
    const { root, run, fakeBundle, sideEffects } = fixture(t);
    const bundle = fakeBundle();

    const stdinRun = run(["agent", "run", "--json"], { input: "来自标准输入的提示", env: { CHIPDECK_PI_BUNDLE: bundle } });
    assert.equal(stdinRun.status, 0);
    assert.equal(sideEffects()[0].argv[1], "来自标准输入的提示");

    const detach = run(["agent", "run", "--detach", "--json"], { input: "提示", env: { CHIPDECK_PI_BUNDLE: bundle } });
    assert.equal(detach.status, 4);
    assert.match(receiptOf(detach.stdout).error!.message, /--detach/);

    const badId = run(["agent", "run", "--operation-id", "not-a-uuid", "--json"], { input: "提示", env: { CHIPDECK_PI_BUNDLE: bundle } });
    assert.equal(badId.status, 2);
    assert.match(receiptOf(badId.stdout).error!.message, /UUID/);

    assert.equal(sideEffects().length, 1, "refused runs must not spawn Pi");
});

test("AP02.05 frozen agent runs replay the original receipt and never re-run unknown operations", (t) => {
    const { root, run, fakeBundle, sideEffects } = fixture(t);
    const prompt = join(root, "prompt.txt");
    writeFileSync(prompt, "分析 UART 波特率配置");
    const operationId = "9f1c6b32-2c86-4a61-9a45-1d0e5f7a8bcd";
    const runArgs = ["agent", "run", "--input-file", prompt, "--operation-id", operationId, "--json"];

    const failedBundle = fakeBundle({ exit: 7 });
    const lost = run(runArgs, { env: { CHIPDECK_PI_BUNDLE: failedBundle } });
    assert.equal(lost.status, 1);
    assert.equal(sideEffects().length, 1);

    const recovered = run(runArgs, { env: { CHIPDECK_PI_BUNDLE: fakeBundle() } });
    assert.equal(recovered.status, 5);
    assert.match(receiptOf(recovered.stdout).error!.message, /没有权威终态记录/);
    assert.equal(sideEffects().length, 1, "an operation without an authoritative result must not be replayed");

    const conflictPrompt = join(root, "other.txt");
    writeFileSync(conflictPrompt, "另一份输入");
    const conflict = run(["agent", "run", "--input-file", conflictPrompt, "--operation-id", operationId, "--json"],
        { env: { CHIPDECK_PI_BUNDLE: fakeBundle() } });
    assert.equal(conflict.status, 2);
    assert.match(receiptOf(conflict.stdout).error!.message, /不同提交/);
    assert.equal(sideEffects().length, 1);

    const completedId = "0b7d2f14-5c3a-4e8b-9f61-2a4d8c6e1f93";
    const completedArgs = ["agent", "run", "--input-file", prompt, "--operation-id", completedId, "--json"];
    const first = run(completedArgs, { env: { CHIPDECK_PI_BUNDLE: fakeBundle() } });
    assert.equal(first.status, 0);
    assert.equal(receiptOf(first.stdout).state, "completed");
    assert.equal((receiptOf(first.stdout).data as { resumed: boolean }).resumed, false);
    const replay = run(completedArgs, { env: { CHIPDECK_PI_BUNDLE: fakeBundle() } });
    assert.equal(replay.status, 0);
    assert.equal((receiptOf(replay.stdout).data as { resumed: boolean }).resumed, true);
    assert.equal(sideEffects().length, 2, "a completed operation replays its receipt without a second run");
});
