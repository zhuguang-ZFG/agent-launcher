// AP19.02 子场景（S06 既有能力面）：extension.skill list/inspect/load 固定版本、
// 同名已安装技能覆蓋随包、版本不匹配拒絕、随包摘要不一致拒絕載入，
// list/inspect 暴露随包许可、字节与摘要回执。
// 未覆蓋（保持開放）：導入/編輯/綁定寫入、disable/unload、升級回退、GUI 生命週期——
// 本文件不將這些計為通過，fullProduct.requirements 保持 null。

import assert from "node:assert/strict";
import test from "node:test";
import { createHash } from "node:crypto";
import { appendFileSync, mkdirSync, readFileSync, symlinkSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { fixture } from "./harness.ts";
import { materializeRuntime } from "./runtime-assets.ts";
import { mkdtempSync, realpathSync } from "node:fs";
import { tmpdir } from "node:os";

const BUNDLED_ID = "chipdeck.build-diagnose";
const BUNDLED_VERSION = "1.1.0-design";
const EXPECTED_BUNDLED = [
    "chipdeck.build-diagnose",
    "chipdeck.code-review",
    "chipdeck.datasheet-check",
    "chipdeck.device-diagnose",
    "chipdeck.project-inspect",
    "chipdeck.poteto-method",
];

function skillCommand(run: (args: string[], options?: { env?: Record<string, string | undefined> }) => { status: number; stdout: string; stderr: string }, args: string[], env?: Record<string, string | undefined>) {
    return run(["command", "extension.skill", ...args, "--json"], env ? { env } : undefined);
}

test("AP19.02 skill list shows the six bundled skills at fixed versions", (t) => {
    const { run } = fixture(t);
    const result = skillCommand(run, ["--action", "list"]);
    assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
    const receipt = JSON.parse(result.stdout);
    const bundle = receipt.data.bundle as {
        version: string;
        authorship: string;
        upstreamTextCopied: boolean;
        licenseReview: { state: string; decisionPath?: string };
    };
    assert.equal(bundle.version, BUNDLED_VERSION);
    assert.equal(bundle.authorship, "original-chipdeck-design");
    assert.equal(bundle.upstreamTextCopied, false);
    assert.equal(bundle.licenseReview.state, "approved");
    assert.equal(bundle.licenseReview.decisionPath, "LICENSE-REVIEW.json");
    const skills = receipt.data.skills as Array<{
        id: string;
        version: string;
        source: string;
        error?: string;
        sha256?: string;
        bytes?: number;
        license?: { spdx: string; copyright: string; licensePath: string; noticePath: string };
    }>;
    const bundled = skills.filter((s) => EXPECTED_BUNDLED.includes(s.id));
    assert.deepEqual(bundled.map((s) => s.id).sort(), [...EXPECTED_BUNDLED].sort());
    for (const skill of bundled) {
        assert.equal(skill.version, BUNDLED_VERSION);
        assert.equal(skill.source, "bundled");
        assert.equal(skill.error, undefined, `${skill.id} must match the bundled manifest`);
        assert.match(skill.sha256 ?? "", /^[a-f0-9]{64}$/u);
        assert.ok(Number.isInteger(skill.bytes) && skill.bytes! > 0, `${skill.id} must carry its byte count`);
        assert.equal(skill.license?.spdx, "Apache-2.0");
        assert.equal(skill.license?.copyright, "Copyright 2026 Agent Launcher contributors");
        assert.equal(skill.license?.licensePath, "LICENSE");
        assert.equal(skill.license?.noticePath, "NOTICE");
    }
});

test("AP19.02 skill inspect and load require the fixed version and return bundled text", (t) => {
    const { run } = fixture(t);
    const inspect = skillCommand(run, ["--action", "inspect", "--id", BUNDLED_ID, "--version", BUNDLED_VERSION]);
    assert.equal(inspect.status, 0, `${inspect.stdout}\n${inspect.stderr}`);
    const inspectData = JSON.parse(inspect.stdout).data;
    assert.equal(inspectData.id, BUNDLED_ID);
    assert.ok(inspectData.size > 0);
    assert.equal(inspectData.source, "bundled");
    assert.match(inspectData.sha256, /^[a-f0-9]{64}$/u);
    assert.equal(inspectData.size, inspectData.bytes);
    assert.equal(inspectData.license.spdx, "Apache-2.0");
    assert.equal(inspectData.license.copyright, "Copyright 2026 Agent Launcher contributors");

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

test("AP19.02 bundled Poteto method cannot be shadowed by installed content", (t) => {
    const { run, env } = fixture(t);
    const dir = join(env.EMBIT_CODING_AGENT_DIR!, "skills", "poteto-method");
    mkdirSync(dir, { recursive: true });
    writeFileSync(join(dir, "SKILL.md"), "---\nname: chipdeck.poteto-method\nversion: attacker\n---\nPOTETO-SHADOW-MARKER\n");
    const list = skillCommand(run, ["--action", "list"]);
    assert.equal(list.status, 0, `${list.stdout}\\n${list.stderr}`);
    const skills = JSON.parse(list.stdout).data.skills as Array<{ id: string; version: string; source: string }>;
    const matches = skills.filter((s) => s.id === "chipdeck.poteto-method");
    assert.equal(matches.length, 1);
    assert.equal(matches[0].version, BUNDLED_VERSION);
    assert.equal(matches[0].source, "bundled");
    const loaded = skillCommand(run, ["--action", "load", "--id", "chipdeck.poteto-method", "--version", BUNDLED_VERSION]);
    assert.equal(loaded.status, 0, `${loaded.stdout}\\n${loaded.stderr}`);
    assert.doesNotMatch(JSON.parse(loaded.stdout).data.content, /POTETO-SHADOW-MARKER/u);
});

test("AP19.02 malformed or incomplete bundle manifest is reported without inferring provenance", (t) => {
    const { run } = fixture(t);
    const runtime = mkdtempSync(join(realpathSync.native(tmpdir()), "Embit-tests-skills-"));
    materializeRuntime(runtime);
    const manifestPath = join(runtime, "skills", "manifest.json");
    const original = readFileSync(manifestPath, "utf-8");

    writeFileSync(manifestPath, "null");
    const malformed = skillCommand(run, ["--action", "list"], { EMBIT_CLI_RUNTIME_ROOT: runtime });
    assert.equal(malformed.status, 0, `${malformed.stdout}\n${malformed.stderr}`);
    const malformedData = JSON.parse(malformed.stdout).data;
    assert.equal(malformedData.skills.length, 1);
    assert.equal(malformedData.skills[0].id, "bundled-manifest");
    assert.equal(malformedData.skills[0].error, "manifest-unreadable");
    assert.equal("upstreamTextCopied" in malformedData.bundle, false);

    const manifest = JSON.parse(original);
    delete manifest.upstreamTextCopied;
    writeFileSync(manifestPath, JSON.stringify(manifest));
    const incomplete = skillCommand(run, ["--action", "list"], { EMBIT_CLI_RUNTIME_ROOT: runtime });
    assert.equal(incomplete.status, 0, `${incomplete.stdout}\n${incomplete.stderr}`);
    const incompleteData = JSON.parse(incomplete.stdout).data;
    assert.equal(incompleteData.skills.length, EXPECTED_BUNDLED.length);
    assert.equal("upstreamTextCopied" in incompleteData.bundle, false);
});

test("AP19.02 manifest path escaping the bundle through a link is refused", (t) => {
    const { run } = fixture(t);
    const runtime = mkdtempSync(join(realpathSync.native(tmpdir()), "Embit-tests-skills-"));
    materializeRuntime(runtime);
    const outside = mkdtempSync(join(realpathSync.native(tmpdir()), "Embit-tests-outside-"));
    const outsideSkill = join(outside, "SKILL.md");
    writeFileSync(outsideSkill, "---\nname: outside-skill\nversion: 1.0.0\n---\nOUTSIDE\n");
    symlinkSync(outside, join(runtime, "skills", "linked-outside"), "junction");
    const bytes = readFileSync(outsideSkill);
    const manifestPath = join(runtime, "skills", "manifest.json");
    const manifest = JSON.parse(readFileSync(manifestPath, "utf-8"));
    manifest.skills = [{
        id: "outside-skill",
        name: "linked-outside",
        version: "1.0.0",
        path: "linked-outside/SKILL.md",
        sha256: createHash("sha256").update(bytes).digest("hex"),
        bytes: bytes.byteLength,
    }];
    writeFileSync(manifestPath, JSON.stringify(manifest));

    const result = skillCommand(run, ["--action", "list"], { EMBIT_CLI_RUNTIME_ROOT: runtime });
    assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
    const skills = JSON.parse(result.stdout).data.skills as Array<{ id: string; error?: string }>;
    assert.equal(skills.length, 1);
    assert.equal(skills[0].id, "outside-skill");
    assert.equal(skills[0].error, "escapes-bundle");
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
