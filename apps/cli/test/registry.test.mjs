// 业务命令与便捷入口共用中文释义。

import test from "node:test";
import assert from "node:assert/strict";
import { COMMANDS, CONVENIENCES, findCommand, validateRegistry, InvalidCommandDefinition } from "../src/registry.mjs";

test("registry contains the documented business commands", () => {
    assert.equal(COMMANDS.length, 38);
    const ids = COMMANDS.map((command) => command.id);
    for (const required of [
        "project.open", "project.select-target", "session.select-model", "session.mode", "session.resume",
        "environment.inspect", "hardware.inspect", "hardware.review", "embedded.configure", "embedded.build", "embedded.clean", "embedded.test",
        "embedded.flash", "embedded.monitor", "debug.start", "simulation.start", "measurement.capture",
        "performance.plan", "task.status", "task.cancel", "extension.mcp", "extension.skill",
        "extension.plugin", "memory.manage", "system.manage", "knowledge.manage", "engineering.choose",
        "project.files", "model.manage", "project.integrate", "project.task", "command.help",
        "device.resource", "host.network", "session.history", "session.fork", "session.answer", "project.git",
    ]) {
        assert.ok(ids.includes(required), `missing ${required}`);
    }
    assert.deepEqual(CONVENIENCES.map((item) => item.name), ["doctor", "help", "version", "project list", "agent sessions"]);
});

test("every command has a Chinese summary, unique aliases, and declared availability", () => {
    assert.equal(validateRegistry(), true);
    const aliases = COMMANDS.flatMap((command) => command.aliases);
    assert.equal(new Set(aliases).size, aliases.length);
    for (const command of COMMANDS) {
        assert.match(command.summary, /[\u4e00-\u9fff]/);
        assert.ok(["available", "unavailable"].includes(command.availability.state));
    }
});

test("invalid definitions are rejected before entering the executable registry", () => {
    assert.throws(() => validateRegistry([{ id: "x.y", aliases: ["x"], summary: "no chinese", params: [], availability: { state: "available" } }]), InvalidCommandDefinition);
    assert.throws(() => validateRegistry([
        { id: "a.b", aliases: ["a"], summary: "中文", availability: { state: "available" } },
        { id: "a.b", aliases: ["c"], summary: "中文", availability: { state: "available" } },
    ]), InvalidCommandDefinition);
});

test("aliases resolve to the canonical command", () => {
    assert.equal(findCommand("simulate").id, "simulation.start");
    assert.equal(findCommand("project-task").id, "project.task");
    assert.equal(findCommand("models").id, "model.manage");
    assert.equal(findCommand("no-such-command"), undefined);
});

test("AP25.01 rejects alias/ID collisions, ambiguous parameters and stale action declarations", () => {
    const source = findCommand("mcp");
    for (const patch of [
        { aliases: ["command.help"] }, { aliases: [" "] }, { aliases: ["mcp", "mcp"] },
        { params: [...source.params, source.params[0]] }, { actions: ["list", "list"] },
        { actionAvailability: { bogus: source.availability } },
        { actionAvailability: { login: { state: "unavailable", reason: "English only" } } },
    ]) assert.throws(() => validateRegistry([{ ...source, ...patch }, findCommand("help")]), InvalidCommandDefinition);
});
