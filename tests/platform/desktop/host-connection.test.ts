import assert from "node:assert/strict";
import { test } from "node:test";
import { callCommand } from "../../../apps/desktop/src/bridge/client.ts";
import { hostStatusSchema } from "../../../apps/desktop/src/bridge/schemas.ts";
import { hostStatus, hostStatusLabel } from "../../../apps/desktop/src/bridge.ts";

test("F12 Host probe accepts no renderer paths and exposes only validated status and counts", async () => {
    let calls = 0;
    const invoke = async () => { calls++; return { state: "authenticated", sessions: 2 }; };
    for (const args of [{}, null, { root: "D:/data" }, { executable: "test.exe" }]) {
        await assert.rejects(callCommand("host_status", args, invoke), /Invalid arguments/);
    }
    assert.equal(calls, 0);
    assert.deepEqual(await callCommand("host_status", undefined, invoke), { state: "authenticated", sessions: 2 });
    for (const value of [null, { state: "authenticated" }, { state: "authenticated", sessions: -1 },
        { state: "authenticated", sessions: 1.5 }, { state: "authenticated", sessions: 2, owner: "path" },
        { state: "offline", sessions: 0 }, { state: "ready" }, { state: "offline", message: "private" }]) {
        assert.equal(hostStatusSchema(value), false);
    }
});

test("F12 Host retries authenticate afresh and remove stale counts on disconnect", async () => {
    const results = [{ state: "no-owner" }, { state: "identity-mismatch" },
        { state: "authenticated", sessions: 4 }, { state: "authenticated", sessions: "wrong" }];
    const invoke = async (command: string, args?: Record<string, unknown>) => {
        assert.equal(command, "host_status");
        assert.equal(args, undefined);
        return results.shift();
    };
    assert.match(hostStatusLabel(await hostStatus(invoke)), /工作根/);
    assert.match(hostStatusLabel(await hostStatus(invoke)), /身份/);
    assert.match(hostStatusLabel(await hostStatus(invoke)), /已认证.*4/);
    assert.deepEqual(await hostStatus(invoke), { state: "offline" });
    assert.deepEqual(await hostStatus(async () => { throw Error("private path"); }), { state: "offline" });
    assert.deepEqual(await hostStatus(), { state: "preview" });
});
