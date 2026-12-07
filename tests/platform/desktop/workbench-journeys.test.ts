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

import {
    TaskAttention,
    groupOutcome,
    projectTimeline,
    type AttentionPorts,
    type TaskEntry,
    type TaskState,
} from "../../../apps/desktop/src/features/workbench/task-attention.ts";

function portSpies(): { counts: Record<string, number>; ports: AttentionPorts } {
    const counts: Record<string, number> = {};
    const port = (name: string) => () => {
        counts[name] = (counts[name] ?? 0) + 1;
        throw new Error(`navigation must never trigger ${name}`);
    };
    return { counts, ports: { createApproval: port("createApproval"), deviceCall: port("deviceCall") } };
}

const taskStates: TaskState[] = ["running", "waiting-approval", "passed", "failed", "unknown", "cancelled"];
const sixteenTasks: TaskEntry[] = Array.from({ length: 16 }, (_, index) => Object.freeze({
    id: `task-${index}`, name: index % 2 === 0 ? "同名目标" : `任务 ${index}`,
    state: taskStates[index % taskStates.length], read: index < 8,
}));

test("F12.6a the sixteen-task snapshot keeps waiting approvals in needs-me after reading", () => {
    const { counts, ports } = portSpies();
    const board = new TaskAttention({ tasks: sixteenTasks, ports });
    const waiting = board.needsMe();
    assert.equal(waiting.length, 3);
    assert.deepEqual(waiting.map((task) => task.id), ["task-1", "task-7", "task-13"]);
    assert.equal(board.markRead("task-1"), true);
    assert.equal(board.needsMe().length, 3);
    assert.equal(board.markRead("task-404"), false);
    assert.deepEqual(counts, {});
});

test("F12.6a a single passed task never turns the whole group into a pass", () => {
    const group = sixteenTasks.slice(0, 4);
    const partial = groupOutcome(group, ["task-0", "task-3"]);
    assert.equal(partial.state, "not-passed");
    if (partial.state !== "not-passed") return;
    assert.deepEqual(partial.failed, ["task-3"]);
    assert.deepEqual(partial.unfinished, ["task-0"]);

    const allPassed = sixteenTasks.map((task) => ({ ...task, state: "passed" as TaskState }));
    assert.deepEqual(groupOutcome(allPassed, ["task-1", "task-2"]), { state: "passed" });
    const waiting = groupOutcome(group, ["task-1"]);
    assert.equal(waiting.state, "not-passed");
    if (waiting.state !== "not-passed") return;
    assert.deepEqual(waiting.waiting, ["task-1"]);
});

test("F12.6a viewing a third target keeps the frozen dual-target scope and same-name ids distinct", () => {
    const { ports } = portSpies();
    const sameName = sixteenTasks.filter((task) => task.name === "同名目标").slice(0, 2);
    assert.equal(sameName.length, 2);
    const board = new TaskAttention({ tasks: sixteenTasks, ports });
    assert.deepEqual(board.freezeScope(["task-0", "task-1"]), ["task-0", "task-1"]);
    assert.deepEqual(board.view("task-2"), { state: "view", targetId: "task-2" });
    assert.deepEqual(board.scope, ["task-0", "task-1"]);
    assert.deepEqual(board.view(sameName[0].id), { state: "view", targetId: sameName[0].id });
    assert.deepEqual(board.view(sameName[1].id), { state: "view", targetId: sameName[1].id });
    assert.deepEqual(board.view("task-404"), { state: "unknown-target", targetId: "task-404" });
});

test("F12.6a dismissing an approval in one window invalidates the other window", () => {
    const { counts, ports } = portSpies();
    const board = new TaskAttention({ tasks: sixteenTasks, ports });
    board.openApproval("task-1", "ap-1", "window-a");
    board.openApproval("task-1", "ap-1", "window-b");
    assert.equal(board.approvalsFor("window-a").length, 1);
    assert.equal(board.approvalsFor("window-b").length, 1);
    const dismissed = board.dismissApproval("ap-1");
    assert.equal(dismissed?.state, "invalidated");
    assert.deepEqual(dismissed?.windows, []);
    assert.equal(board.approvalsFor("window-a").length, 0);
    assert.equal(board.approvalsFor("window-b").length, 0);
    assert.deepEqual(counts, {});
});

test("F12.6a reconnect without sync refuses actions while keyboard return keeps the scope", () => {
    const { counts, ports } = portSpies();
    const board = new TaskAttention({ tasks: sixteenTasks, ports });
    board.freezeScope(["task-0", "task-1"]);
    board.reconnect();
    assert.deepEqual(board.act(), { state: "refused", reason: "重连后尚未同步；请先完成同步再操作。" });
    assert.deepEqual(board.back(), { destination: "workbench", scope: ["task-0", "task-1"], createdApproval: false });
    board.sync();
    assert.deepEqual(board.act(), { state: "ok" });
    assert.deepEqual(counts, {});
});

test("F12.6a closing notifications never creates approvals or device calls", () => {
    const { counts, ports } = portSpies();
    const board = new TaskAttention({ tasks: sixteenTasks, ports });
    board.openApproval("task-1", "ap-1", "window-a");
    board.openApproval("task-7", "ap-2", "window-a");
    assert.deepEqual(board.closeNotification("ap-1"), { state: "closed" });
    assert.deepEqual(board.closeNotification("ap-2"), { state: "closed" });
    assert.equal(board.needsMe().length, 3);
    assert.deepEqual(counts, {});
});

test("F12.6a timeline projection aligns only valid segments and lists the rest", () => {
    const projection = projectTimeline([
        { id: "b", state: "valid", startMs: 200, endMs: 300 },
        { id: "a", state: "valid", startMs: 100, endMs: 200 },
        { id: "c", state: "invalid", startMs: 300, endMs: 400 },
        { id: "d", state: "missing", startMs: 400, endMs: 500 },
        { id: "e", state: "valid", startMs: 500, endMs: 500 },
    ]);
    assert.deepEqual(projection.aligned.map((segment) => segment.id), ["a", "b"]);
    assert.deepEqual(projection.invalid, ["c", "e"]);
    assert.deepEqual(projection.missing, ["d"]);
});

import { COMMANDS } from "../../../apps/cli/src/registry.mjs";
import {
    WorkbenchLayout,
    type MigratedEntry,
    type OpsPorts,
    type RegistryCommandRef,
} from "../../../apps/desktop/src/features/workbench/workbench-layout.ts";

const registry = COMMANDS as unknown as readonly RegistryCommandRef[];

const entries: readonly MigratedEntry[] = [
    { oldEntry: "旧格式工具箱", landing: "editor", commandId: "project.files" },
    { oldEntry: "旧环境检查", landing: "profiling", commandId: "environment.inspect" },
    { oldEntry: "旧端口诊断", landing: "connection", commandId: "host.network" },
    { oldEntry: "旧构建缓存清理", landing: "build", commandId: "embedded.clean" },
];

function opsSpies(): { counts: Record<string, number>; ports: OpsPorts; allow: () => void } {
    const counts: Record<string, number> = {};
    let strict = true;
    const port = (name: string) => () => {
        counts[name] = (counts[name] ?? 0) + 1;
        if (strict) throw new Error(`optional action must never run silently: ${name}`);
    };
    return {
        counts,
        allow: () => { strict = false; },
        ports: {
            formatDocument: port("formatDocument"), checkEnvironment: port("checkEnvironment"),
            diagnosePorts: port("diagnosePorts"), cleanBuildCache: port("cleanBuildCache"),
        },
    };
}

function shell(density: "wide" | "narrow", extras: { entries?: readonly MigratedEntry[]; waveformService?: { available: boolean } } = {}) {
    const { counts, ports, allow } = opsSpies();
    const layout = new WorkbenchLayout({
        density, entries: extras.entries ?? entries, commands: registry, ports,
        waveformService: extras.waveformService,
    });
    return { counts, layout, allow };
}

test("F12.4a-i wide and narrow shells keep all five regions reachable and evidence docked", () => {
    const wide = shell("wide").layout;
    assert.deepEqual(wide.regions(), [
        { region: "projects", reach: "docked" }, { region: "center", reach: "docked" },
        { region: "agent", reach: "docked" }, { region: "evidence", reach: "docked" },
    ]);
    const narrow = shell("narrow").layout;
    const regions = narrow.regions();
    assert.equal(regions.length, 4);
    assert.deepEqual(regions.find((entry) => entry.region === "agent"), { region: "agent", reach: "overlay" });
    assert.deepEqual(regions.find((entry) => entry.region === "evidence"), { region: "evidence", reach: "docked" });
    assert.equal(narrow.snapshot.agent, "overlay");
    assert.deepEqual(narrow.keyboardOrder(), ["projects", "center", "agent", "evidence"]);
});

test("F12.4a-i page theme and target switches preserve draft focus and layout", () => {
    const { layout } = shell("narrow");
    layout.setDraft("宽度切换前的草稿");
    layout.focusRegion("center");
    layout.selectTarget("target-a");
    layout.switchPage("diagnostics");
    layout.switchTheme("dark");
    layout.selectTarget("target-b");
    const after = layout.snapshot;
    assert.equal(after.draft, "宽度切换前的草稿");
    assert.equal(after.focus, "center");
    assert.equal(after.density, "narrow");
    assert.equal(after.agent, "overlay");
    assert.equal(after.theme, "dark");
    assert.equal(after.page, "diagnostics");
    assert.equal(after.target, "target-b");
});

test("F12.4a-i opening original evidence returns to the exact prior workbench state", () => {
    const { layout } = shell("wide");
    layout.setDraft("证据前的草稿");
    layout.focusRegion("evidence");
    layout.selectTarget("target-a");
    layout.switchPage("tasks");
    const before = layout.snapshot;
    assert.deepEqual(layout.openEvidence("task-9"), { state: "evidence", taskId: "task-9", source: "original" });
    assert.deepEqual(layout.back(), { state: "restored", snapshot: before });
});

test("F12.4a-i palette resolves registry commands and refuses unknown queries", () => {
    const { layout } = shell("wide");
    const flash = layout.palette("embedded.flash");
    assert.equal(flash.state, "ok");
    if (flash.state !== "ok") return;
    assert.deepEqual(flash.commandIds, ["embedded.flash"]);
    const alias = registry.find((command) => (command.aliases ?? []).length > 0);
    assert.ok(alias);
    const viaAlias = layout.palette((alias as RegistryCommandRef).aliases![0]);
    assert.equal(viaAlias.state, "ok");
    if (viaAlias.state !== "ok") return;
    assert.equal(viaAlias.commandIds.includes(alias!.id), true);
    assert.deepEqual(layout.palette("no.such.command"), { state: "not-found", query: "no.such.command" });
});

test("F12.4a-i entry migration keeps original commandId and rejects toolbox landings", () => {
    const { layout } = shell("wide");
    assert.deepEqual(layout.validateMigration(), { state: "ok", count: 4 });
    const bad = shell("wide", {
        entries: [
            ...entries,
            { oldEntry: "常驻工具箱", landing: "toolbox" as never, commandId: "embedded.flash" },
            { oldEntry: "幽灵命令", landing: "editor", commandId: "ghost.command" },
        ],
    }).layout;
    const result = bad.validateMigration();
    assert.equal(result.state, "violations");
    if (result.state !== "violations") return;
    assert.equal(result.violations.some((line) => line.includes("常驻工具箱")), true);
    assert.equal(result.violations.some((line) => line.includes("ghost.command")), true);
});

test("F12.4a-i optional actions without a selected target make zero operational calls", () => {
    const { counts, layout, allow } = shell("wide");
    for (const action of ["formatDocument", "checkEnvironment", "diagnosePorts", "cleanBuildCache"] as const) {
        assert.deepEqual(layout.runOptional(action), { state: "refused", reason: "未选择目标；不发起运营调用。" });
    }
    assert.deepEqual(counts, {});
    allow();
    layout.selectTarget("target-a");
    assert.deepEqual(layout.runOptional("formatDocument"), { state: "ran" });
    assert.deepEqual(counts, { formatDocument: 1 });
});

test("F12.4a-i missing waveform service and mixed-project re-verify stay explainable gaps", () => {
    const { layout } = shell("wide");
    const panel = layout.expand({ kind: "waveform", id: "sig-1" });
    assert.equal(panel.panel, "waveform");
    assert.equal(panel.state, "gap");
    assert.match(panel.reason ?? "", /服务未接入/);
    assert.deepEqual(layout.expand({ kind: "code", id: "file-1" }), { panel: "code", state: "ready" });
    const reverify = layout.reverify();
    assert.equal(reverify.state, "blocked");
    assert.match(reverify.reason, /真实服务与指针证据/);
    const ready = shell("wide", { waveformService: { available: true } }).layout;
    assert.deepEqual(ready.expand({ kind: "waveform", id: "sig-1" }), { panel: "waveform", state: "ready" });
});
