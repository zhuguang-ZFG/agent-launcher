// AP19.02 子场景（S06 既有能力面）：extension.skill list/inspect/load 固定版本、
// 同名已安装技能覆蓋随包、版本不匹配拒絕、随包摘要不一致拒絕載入。
// 未覆蓋（保持開放）：導入/編輯/綁定寫入、disable/unload、升級回退、GUI 生命週期——
// 本文件不將這些計為通過，fullProduct.requirements 保持 null。

import assert from "node:assert/strict";
import test from "node:test";
import { appendFileSync, mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { fixture } from "./harness.ts";
import { materializeRuntime } from "./runtime-assets.ts";
import { mkdtempSync, realpathSync } from "node:fs";
import { tmpdir } from "node:os";

const BUNDLED_ID = "chipdeck.build-diagnose";
const BUNDLED_VERSION = "1.0.0-design";
const EXPECTED_BUNDLED = [
    "chipdeck.build-diagnose",
    "chipdeck.code-review",
    "chipdeck.datasheet-check",
    "chipdeck.device-diagnose",
    "chipdeck.project-inspect",
];

function skillCommand(run: (args: string[], options?: { env?: Record<string, string | undefined> }) => { status: number; stdout: string; stderr: string }, args: string[], env?: Record<string, string | undefined>) {
    return run(["command", "extension.skill", ...args, "--json"], env ? { env } : undefined);
}

test("AP19.02 skill list shows the five bundled skills at fixed versions", (t) => {
    const { run } = fixture(t);
    const result = skillCommand(run, ["--action", "list"]);
    assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
    const receipt = JSON.parse(result.stdout);
    const skills = receipt.data.skills as Array<{ id: string; version: string; source: string; error?: string }>;
    const bundled = skills.filter((s) => EXPECTED_BUNDLED.includes(s.id));
    assert.deepEqual(bundled.map((s) => s.id).sort(), [...EXPECTED_BUNDLED].sort());
    for (const skill of bundled) {
        assert.equal(skill.version, BUNDLED_VERSION);
        assert.equal(skill.source, "bundled");
        assert.equal(skill.error, undefined, `${skill.id} must match the bundled manifest`);
    }
});

test("AP19.02 skill inspect and load require the fixed version and return bundled text", (t) => {
    const { run } = fixture(t);
    const inspect = skillCommand(run, ["--action", "inspect", "--id", BUNDLED_ID, "--version", BUNDLED_VERSION]);
    assert.equal(inspect.status, 0, `${inspect.stdout}\n${inspect.stderr}`);
    const inspectData = JSON.parse(inspect.stdout).data;
    assert.equal(inspectData.id, BUNDLED_ID);
    assert.ok(inspectData.size > 0);

    const loaded = skillCommand(run, ["--action", "load", "--id", BUNDLED_ID, "--version", BUNDLED_VERSION]);
    assert.equal(loaded.status, 0, `${loaded.stdout}\n${loaded.stderr}`);
    const loadedData = JSON.parse(loaded.stdout).data;
    assert.match(loadedData.content, /构建|诊断|build/u);
    assert.match(loadedData.note, /不授予脚本权限/);

    const wrongVersion = skillCommand(run, ["--action", "load", "--id", BUNDLED_ID, "--version", "9.9.9"]);
    assert.notEqual(wrongVersion.status, 0);
    assert.match(`${wrongVersion.stdout}\n${wrongVersion.stderr}`, /固定版本不匹配/);
});

test("AP19.02 installed skill with the same id shadows the bundled one", (t) => {
    const { root, run, env } = fixture(t);
    const dir = join(env.EMBIT_CODING_AGENT_DIR!, "skills", "build-diagnose");
    mkdirSync(dir, { recursive: true });
    writeFileSync(join(dir, "SKILL.md"), "---\nname: chipdeck.build-diagnose\nversion: 9.9.9\n---\nINSTALLED-SHADOW-MARKER\n");
    const list = skillCommand(run, ["--action", "list"]);
    assert.equal(list.status, 0, `${list.stdout}\n${list.stderr}`);
    const skills = JSON.parse(list.stdout).data.skills as Array<{ id: string; version: string; source: string }>;
    const matches = skills.filter((s) => s.id === BUNDLED_ID);
    assert.equal(matches.length, 1, "same-name installed skill must replace the bundled entry");
    assert.equal(matches[0].version, "9.9.9");
    assert.equal(matches[0].source, "agent");

    const loaded = skillCommand(run, ["--action", "load", "--id", BUNDLED_ID, "--version", "9.9.9"]);
    assert.equal(loaded.status, 0, `${loaded.stdout}\n${loaded.stderr}`);
    assert.match(JSON.parse(loaded.stdout).data.content, /INSTALLED-SHADOW-MARKER/);
    void root;
});

test("AP19.02 bundled skill whose bytes no longer match the manifest is refused", (t) => {
    const { root, run } = fixture(t);
    const runtime = mkdtempSync(join(realpathSync.native(tmpdir()), "Embit-tests-skills-"));
    materializeRuntime(runtime);
    appendFileSync(join(runtime, "skills", "build-diagnose", "SKILL.md"), "\nTAMPERED\n");
    const result = skillCommand(run, ["--action", "load", "--id", BUNDLED_ID, "--version", BUNDLED_VERSION], { EMBIT_CLI_RUNTIME_ROOT: runtime });
    assert.notEqual(result.status, 0, `${result.stdout}\n${result.stderr}`);
    assert.match(`${result.stdout}\n${result.stderr}`, /清单不一致|拒绝加载/);
    void root;
});
