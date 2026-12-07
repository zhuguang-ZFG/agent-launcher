import assert from "node:assert/strict";
import { test } from "node:test";
import { PanelRegistry } from "../../../apps/desktop/src/features/workbench/PanelRegistry.ts";

const registry = () => new PanelRegistry({
    schema: { min: 1, max: 2 },
    capabilities: { dataSources: ["builds", "signals"], commands: ["task.cancel", "terminal.open"] },
});

function panel(overrides: Record<string, unknown> = {}): any {
    return {
        id: "builds", title: "构建", schemaVersion: 1,
        requires: { data: ["builds"], commands: ["task.cancel"] },
        view: { kind: "list", source: "builds" },
        ...overrides,
    };
}

test("F12.9 compatible panels project into layout order with negotiated sources", () => {
    const layout = {
        schemaVersion: 1,
        panels: [
            panel(),
            panel({ id: "signals", title: "信号", requires: { data: ["signals"] }, view: { kind: "meter", source: "signals" } }),
            panel({ id: "terminal", title: "终端", requires: { commands: ["terminal.open"] }, view: { kind: "table", source: "terminal" } }),
        ],
    };
    const before = JSON.parse(JSON.stringify(layout));
    const projection = registry().project(layout);
    assert.equal(projection.layoutSchema, "supported");
    assert.equal(projection.writable, true);
    assert.deepEqual(projection.notices, []);
    assert.deepEqual(projection.slots.map((slot) => [slot.state, slot.panelId]), [
        ["ready", "builds"], ["ready", "signals"], ["ready", "terminal"],
    ]);
    const first = projection.slots[0];
    assert.deepEqual(first, { state: "ready", panelId: "builds", title: "构建", view: { kind: "list", source: "builds" } });
    assert.deepEqual(layout, before, "projection must not mutate the stored layout");
});

test("F12.9 missing sources keep the slot with a repair placeholder", () => {
    const projection = registry().project({
        schemaVersion: 1,
        panels: [
            panel({ id: "flashing", title: "烧录", requires: { data: ["devices"], commands: ["flash.write"] }, view: { kind: "key-value", source: "devices" } }),
            panel(),
        ],
    });
    assert.equal(projection.slots.length, 2);
    const missing = projection.slots[0];
    assert.equal(missing.state, "placeholder");
    assert.equal((missing as any).reason, "missing-sources");
    assert.deepEqual((missing as any).missing, ["data:devices", "command:flash.write"]);
    assert.match((missing as any).repair, /设置中重新连接服务/);
    assert.equal(projection.slots[1].state, "ready");
});

test("F12.9 unsupported view kinds and embedded HTML never execute", () => {
    const projection = registry().project({
        schemaVersion: 1,
        panels: [
            panel({ id: "html-panel", view: { kind: "html", source: "raw" } }),
            panel({ id: "script-panel", view: { kind: "list", source: "builds", html: "<script>fetch('https://evil.test')</script>", script: "steal()" } }),
        ],
    });
    assert.equal((projection.slots[0] as any).reason, "unsupported-view");
    const ready = projection.slots[1] as any;
    assert.equal(ready.state, "ready");
    assert.deepEqual(ready.view, { kind: "list", source: "builds" });
    assert.equal(JSON.stringify(projection).includes("<script>"), false);
    assert.equal(JSON.stringify(projection).includes("steal()"), false);
});

test("F12.9 newer layouts stay read-only and are not silently downgraded", () => {
    const projection = registry().project({
        schemaVersion: 3,
        panels: [panel({ id: "future", title: "未来面板", schemaVersion: 3, view: { kind: "chart3d", source: "future" } })],
    });
    assert.equal(projection.layoutSchema, "too-new");
    assert.equal(projection.writable, false);
    assert.equal(projection.slots.length, 1);
    assert.equal((projection.slots[0] as any).reason, "unknown-layout-schema");
    assert.match((projection.slots[0] as any).repair, /不会覆盖其配置/);
    assert.match(projection.notices[0], /只读/);
});

test("F12.9 panel schema bounds and old declarations degrade to placeholders", () => {
    const projection = registry().project({
        schemaVersion: 2,
        panels: [
            panel({ id: "too-new", schemaVersion: 3 }),
            panel({ id: "too-old", schemaVersion: 0 }),
        ],
    });
    assert.equal((projection.slots[0] as any).reason, "unknown-panel-schema");
    assert.match((projection.slots[0] as any).repair, /高于当前支持上限 2/);
    assert.equal((projection.slots[1] as any).reason, "panel-schema-too-old");
    assert.match((projection.slots[1] as any).repair, /低于当前支持下限 1/);
});

test("F12.9 duplicate ids keep the first declaration and flag the repeat", () => {
    const projection = registry().project({
        schemaVersion: 1,
        panels: [panel(), panel({ title: "重复构建" })],
    });
    assert.equal(projection.slots[0].state, "ready");
    assert.equal((projection.slots[1] as any).reason, "duplicate-id");
    assert.equal(projection.slots[1].title, "重复构建");
});

test("F12.9 malformed entries and layouts keep their positions without clearing slots", () => {
    const projection = registry().project({
        schemaVersion: 1,
        panels: [
            panel(),
            { id: "broken", title: "损坏", schemaVersion: 1, view: { kind: "list" } },
            null,
            "panel-text",
        ],
    });
    assert.equal(projection.slots.length, 4);
    assert.equal(projection.slots[0].state, "ready");
    assert.equal((projection.slots[1] as any).reason, "invalid-contribution");
    assert.equal((projection.slots[2] as any).reason, "invalid-contribution");
    assert.equal((projection.slots[2] as any).panelId, "panel-2");
    assert.equal((projection.slots[3] as any).panelId, "panel-3");

    const unreadable = registry().project({ schemaVersion: 1 } as any);
    assert.deepEqual(unreadable.slots, []);
    assert.equal(unreadable.writable, false);
    assert.match(unreadable.notices[0], /未改写原配置/);
});
