import assert from "node:assert/strict";
import { test } from "node:test";
import { COMMANDS } from "../../../apps/cli/src/registry.mjs";
import {
    candidates,
    describeCommands,
    resolveHelp,
    type RegistryCommand,
} from "../../../apps/desktop/src/features/commands/command-help.ts";

const registry = COMMANDS as unknown as readonly RegistryCommand[];

function synthetic(overrides: Record<string, unknown>): RegistryCommand {
    return {
        id: "demo.run", aliases: ["run"], summary: "演示命令的中文说明",
        params: [{ name: "target", value: "required", help: "目标的中文说明" }],
        availability: { state: "available" },
        ...overrides,
    } as RegistryCommand;
}

test("F12.4a help, palette and slash candidates share the registry's Chinese summaries and reasons", () => {
    const catalog = describeCommands(registry);
    assert.equal(catalog.withheld.length, 0);
    assert.equal(catalog.entries.length, registry.length);
    for (const [index, entry] of catalog.entries.entries()) {
        const source = registry[index];
        assert.equal(entry.commandId, source.id);
        assert.equal(entry.summary, source.summary);
        assert.equal(entry.slash, `/${source.aliases[0]}`);
        assert.deepEqual([...entry.aliases], [...source.aliases]);
        if (source.availability.state === "unavailable") {
            assert.equal(entry.available, false);
            assert.equal(entry.reason, source.availability.reason);
        } else {
            assert.equal(entry.available, true);
            assert.equal(entry.reason, null);
        }
    }
    const offers = candidates(catalog);
    assert.equal(offers.length, catalog.entries.length);
    for (const [index, offer] of offers.entries()) {
        assert.equal(offer.commandId, catalog.entries[index].commandId);
        assert.equal(offer.summary, catalog.entries[index].summary);
        assert.equal(offer.reason, catalog.entries[index].reason);
    }
    const flash = catalog.entries.find((entry) => entry.commandId === "embedded.flash");
    assert.equal(flash?.available, false);
    assert.match(flash?.reason ?? "", /烧录与设备绑定服务/);
});

test("F12.4a contributions without Chinese descriptions never become executable entries", () => {
    const catalog = describeCommands([
        synthetic({}),
        synthetic({ id: "demo.english", aliases: ["english"], summary: "Run the demo task" }),
        synthetic({ id: "demo.param", aliases: ["param"], params: [{ name: "x", value: "required", help: "no chinese" }] }),
        synthetic({ id: "demo.noavail", aliases: ["noavail"], availability: undefined }),
        synthetic({ id: "demo.noreason", aliases: ["noreason"], availability: { state: "unavailable" } }),
    ]);
    assert.deepEqual(catalog.entries.map((entry) => entry.commandId), ["demo.run"]);
    assert.deepEqual(catalog.withheld, [
        { commandId: "demo.english", reason: "missing-chinese-summary" },
        { commandId: "demo.param", reason: "missing-chinese-parameter-help" },
        { commandId: "demo.noavail", reason: "missing-availability" },
        { commandId: "demo.noreason", reason: "missing-unavailable-reason" },
    ]);
    assert.equal(candidates(catalog).length, 1);
});

test("F12.4a action-level availability stays separate from the command availability", () => {
    const catalog = describeCommands(registry);
    const mcp = catalog.entries.find((entry) => entry.commandId === "extension.mcp");
    assert.equal(mcp?.available, true);
    const mcpActions = new Map((mcp?.actions ?? []).map((action) => [action.name, action]));
    assert.equal(mcpActions.get("list")?.available, true);
    assert.equal(mcpActions.get("list")?.reason, null);
    assert.equal(mcpActions.get("status")?.available, false);
    assert.equal(mcpActions.get("status")?.reason, "MCP 受管连接、授权预览与目录发现服务未接入本 CLI");

    const plugin = catalog.entries.find((entry) => entry.commandId === "extension.plugin");
    const pluginActions = new Map((plugin?.actions ?? []).map((action) => [action.name, action]));
    assert.equal(pluginActions.get("inspect")?.available, true);
    assert.equal(pluginActions.get("enable")?.available, false);
    assert.match(pluginActions.get("enable")?.reason ?? "", /插件启用\/停用/);
});

test("F12.4a id and unique alias resolve to the same named service entry", () => {
    const catalog = describeCommands(registry);
    const byAlias = resolveHelp(catalog, "flash");
    const byId = resolveHelp(catalog, "embedded.flash");
    assert.equal(byAlias.state, "found");
    assert.equal(byId.state, "found");
    if (byAlias.state !== "found" || byId.state !== "found") return;
    assert.equal(byAlias.entry, byId.entry);
    assert.equal(byAlias.entry.commandId, "embedded.flash");

    const unknown = resolveHelp(catalog, "definitely-not-a-command");
    assert.deepEqual(unknown, { state: "not-found", query: "definitely-not-a-command" });
    assert.equal(candidates(catalog).some((offer) => offer.slash === "/definitely-not-a-command"), false);
});

test("F12.4a an ambiguous alias is refused instead of picking one command", () => {
    const catalog = describeCommands([
        synthetic({}),
        synthetic({ id: "demo.other", summary: "另一个演示命令的中文说明" }),
    ]);
    const ambiguous = resolveHelp(catalog, "run");
    assert.deepEqual(ambiguous, { state: "ambiguous", query: "run", commandIds: ["demo.run", "demo.other"] });
    const unique = resolveHelp(catalog, "demo.other");
    assert.equal(unique.state, "found");
});

test("F12.4a every projection is generated from the registry, never a static table", () => {
    const moved = synthetic({
        id: "embedded.flash",
        aliases: ["flash"],
        summary: "改写后的烧录中文说明",
        availability: { state: "unavailable", reason: "设备服务未连接" },
    });
    const catalog = describeCommands([moved]);
    assert.equal(catalog.entries[0].summary, "改写后的烧录中文说明");
    assert.equal(catalog.entries[0].reason, "设备服务未连接");
    const offer = candidates(catalog)[0];
    assert.equal(offer.summary, "改写后的烧录中文说明");
    assert.equal(offer.available, false);
    assert.equal(offer.reason, "设备服务未连接");
});
