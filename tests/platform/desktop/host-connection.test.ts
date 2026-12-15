import assert from "node:assert/strict";
import { test } from "node:test";
import { callCommand } from "../../../apps/desktop/src/bridge/client.ts";
import { hostStatusSchema } from "../../../apps/desktop/src/bridge/schemas.ts";
import { hostStatus, hostStatusLabel } from "../../../apps/desktop/src/bridge.ts";

const emptyPhases = {
    starting: 0, idle: 0, running: 0, "awaiting-approval": 0,
    cancelling: 0, interrupted: 0, faulted: 0, closed: 0,
};

test("F12 Host probe accepts no renderer paths and exposes only validated status and counts", async () => {
    let calls = 0;
    const status = {
        state: "authenticated", sessions: 36,
        phases: {
            starting: 1, idle: 2, running: 3, "awaiting-approval": 4,
            cancelling: 5, interrupted: 6, faulted: 7, closed: 8,
        },
    };
    const invoke = async () => { calls++; return status; };
    for (const args of [{}, null, { root: "D:/data" }, { executable: "test.exe" }]) {
        await assert.rejects(callCommand("host_status", args, invoke), /Invalid arguments/);
    }
    assert.equal(calls, 0);
    assert.deepEqual(await callCommand("host_status", undefined, invoke), status);
    assert.equal(hostStatusSchema({ state: "authenticated", sessions: 0, phases: emptyPhases }), true);
    for (const state of ["no-owner", "no-runtime", "identity-mismatch", "offline"]) {
        assert.equal(hostStatusSchema({ state }), true);
        assert.equal(hostStatusSchema({ state, phases: emptyPhases }), false);
    }
    for (const value of [null, { state: "authenticated" }, { state: "authenticated", sessions: 0 },
        { ...status, sessions: -1 }, { ...status, sessions: 1.5 }, { ...status, owner: "path" },
        { state: "offline", sessions: 0 }, { state: "ready" }, { state: "offline", message: "private" }]) {
        assert.equal(hostStatusSchema(value), false);
    }
});

test("F12 Host requires all eight phase counts to be safe nonnegative integers summing to sessions", () => {
    const status = { state: "authenticated", sessions: 1 };
    const { closed, ...incomplete } = emptyPhases;
    for (const phases of [
        null, [], emptyPhases, { ...incomplete, running: 1 }, { ...incomplete, running: 1, unknown: closed },
        { ...emptyPhases, idle: -1, running: 2 }, { ...emptyPhases, idle: 0.5, running: 0.5 },
        { ...emptyPhases, idle: "1" }, { ...emptyPhases, running: true },
    ]) {
        assert.equal(hostStatusSchema({ ...status, phases }), false, JSON.stringify(phases));
    }
    const unsafe = Number.MAX_SAFE_INTEGER + 1;
    assert.equal(hostStatusSchema({ ...status, sessions: unsafe, phases: { ...emptyPhases, idle: unsafe } }), false);
});

test("F12 Host retries authenticate afresh and remove stale counts on disconnect", async () => {
    const results = [{ state: "no-owner" }, { state: "identity-mismatch" },
        { state: "authenticated", sessions: 4, phases: { ...emptyPhases, running: 3, "awaiting-approval": 1 } },
        { state: "authenticated", sessions: 4, phases: { ...emptyPhases, running: 3 } }];
    const invoke = async (command: string, args?: Record<string, unknown>) => {
        assert.equal(command, "host_status");
        assert.equal(args, undefined);
        return results.shift();
    };
    assert.match(hostStatusLabel(await hostStatus(invoke)), /工作根/);
    assert.match(hostStatusLabel(await hostStatus(invoke)), /身份/);
    assert.equal(hostStatusLabel(await hostStatus(invoke)), "Host 已认证 · 4 个会话");
    assert.deepEqual(await hostStatus(invoke), { state: "offline" });
    assert.deepEqual(await hostStatus(async () => { throw Error("private path"); }), { state: "offline" });
    assert.deepEqual(await hostStatus(), { state: "preview" });
});
