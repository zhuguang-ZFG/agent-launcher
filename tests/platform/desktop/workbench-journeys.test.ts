import assert from "node:assert/strict";
import { test } from "node:test";
import {
    ProjectCheck,
    type ForbiddenPorts,
    type ProfileSnapshot,
} from "../../../apps/desktop/src/features/workbench/project-check.ts";

function spies(): { counts: Record<string, number>; forbidden: ForbiddenPorts } {
    const counts: Record<string, number> = {};
    const port = (name: string) => () => {
        counts[name] = (counts[name] ?? 0) + 1;
        throw new Error(`forbidden port ${name} must never be used by a read-only check`);
    };
    const forbidden: ForbiddenPorts = {
        runHook: port("runHook"), vendorTool: port("vendorTool"), install: port("install"),
        model: port("model"), device: port("device"), egress: port("egress"), writeFile: port("writeFile"),
    };
    return { counts, forbidden };
}

const profile: ProfileSnapshot = Object.freeze({
    formatVersion: 1,
    targets: Object.freeze([
        Object.freeze({ id: "app", format: "cmake", adapter: "cmake-adapter" }),
        Object.freeze({ id: "boot", format: "unknown", adapter: null }),
        Object.freeze({ id: "legacy", format: "keil", adapter: null }),
    ]),
});

test("F12.3a a synthetic profile yields scope-explicit per-target findings", () => {
    const { counts, forbidden } = spies();
    const check = new ProjectCheck({ serviceAvailable: true, forbidden });
    const result = check.check(profile);
    assert.equal(result.state, "checked");
    if (result.state !== "checked") return;
    assert.deepEqual(result.findings.map((finding) => [finding.targetId, finding.state]), [
        ["app", "checked"], ["boot", "format-unknown"], ["legacy", "adapter-missing"],
    ]);
    assert.match(result.findings[1].detail, /无法识别/);
    assert.match(result.findings[2].detail, /不安装工具/);
    assert.equal(Array.isArray(result.scope), true);
    assert.equal(result.scope.some((line) => line.includes("未写入工程文件")), true);
    assert.deepEqual(counts, {});
});

test("F12.3a skipping is explicit and re-entering runs the read-only check again", () => {
    const { counts, forbidden } = spies();
    const check = new ProjectCheck({ serviceAvailable: true, forbidden });
    assert.deepEqual(check.skip(), { state: "skipped" });
    const result = check.check(profile);
    assert.equal(result.state, "checked");
    assert.deepEqual(counts, {});
});

test("F12.3a a missing profile service explains the gap instead of an empty pass", () => {
    const check = new ProjectCheck({ serviceAvailable: false });
    const result = check.check(profile);
    assert.equal(result.state, "unavailable");
    if (result.state !== "unavailable") return;
    assert.match(result.reason, /工程画像服务未接入/);
    assert.match(result.reason, /不以空的通过报告代替/);
});

test("F12.3a an unreadable profile is refused without guesses", () => {
    const check = new ProjectCheck({ serviceAvailable: true });
    assert.equal(check.check(null).state, "unavailable");
    const broken = check.check({ formatVersion: 0.5, targets: [] } as unknown as ProfileSnapshot);
    assert.equal(broken.state, "unavailable");
});

test("F12.3a the read-only check never touches hooks, tools, install, model, device, egress or files", () => {
    const { counts, forbidden } = spies();
    const check = new ProjectCheck({ serviceAvailable: true, forbidden });
    check.check(profile);
    check.skip();
    check.check(profile);
    assert.deepEqual(counts, {});
});

test("F12.3a an empty-target profile still reports its read-only scope", () => {
    const check = new ProjectCheck({ serviceAvailable: true });
    const result = check.check({ formatVersion: 1, targets: [] });
    assert.equal(result.state, "checked");
    if (result.state !== "checked") return;
    assert.deepEqual(result.findings, []);
    assert.equal(result.scope.some((line) => line.includes("未访问设备")), true);
});
