import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { checkHookBinding, decodeContract, schemaBundle, schemaDigest } from "../../../packages/contracts/src/index.ts";

function sample(id: string): object {
    const fixtures = JSON.parse(readFileSync(new URL("./fixtures/hooks.json", import.meta.url), "utf8"));
    return fixtures.find((fixture: { id: string }) => fixture.id === id).input;
}

test("hooks bind exact v1 schema closures", () => {
    for (const [name, digest] of Object.entries({
        HookDefinition: "85495f9bc5f0c7e510357c30866c6aa000bfeed748230d02481fbfb6485a81c8",
        HookInvocation: "e91c72eeb82ca2ce9a8e2ded2caaf0d7eb98fa0b853bb47e2c55aac452b3c898",
    })) {
        assert.equal(schemaDigest(name), digest);
        assert.deepEqual(schemaBundle(name).files.map(file => file.path), ["envelopes.json", "hooks.json"]);
    }
});

test("hooks restrict outcomes by event and state", () => {
    const source = sample("hook-invocation-allow");
    const gates = ["task.preflight", "tool.before"];
    const observers = ["tool.after", "task.settled", "task.cancelled", "session.recovered", "evidence.created"];
    for (const event of [...gates, ...observers]) {
        const outcomes = gates.includes(event) ? ["allow", "require-approval", "defer"] : ["observe"];
        for (const outcome of ["allow", "require-approval", "defer", "observe", "deny", "rewrite", undefined]) {
            const check = () => decodeContract("HookInvocation", JSON.stringify({ ...source, event, state: "succeeded", outcome }));
            if (outcome && outcomes.includes(outcome)) assert.doesNotThrow(check);
            else assert.throws(check, { code: "InvalidContract" });
        }
    }
    for (const state of ["queued", "running", "failed", "timed-out", "cancelled", "unknown", "denied"]) {
        assert.throws(() => decodeContract("HookInvocation", JSON.stringify({ ...source, state })), { code: "InvalidContract" });
    }
});

test("hooks refuse stale bindings, repeated dispatch and expanded permissions", () => {
    const definition = decodeContract("HookDefinition", JSON.stringify(sample("hook-definition-exact")));
    const source = sample("hook-invocation-allow");
    const queued = decodeContract("HookInvocation", JSON.stringify({ ...source, state: "queued", outcome: undefined }));
    const authority = { operationId: queued.operationId, eventRevision: 1, permissionEpoch: "7", grantedCapabilities: ["project.read"] };
    checkHookBinding(definition, queued, authority);
    for (const change of [{ version: 2 }, { digest: "0".repeat(64) }, { id: "other.audit" }, { event: "tool.after" as const }]) {
        assert.throws(() => checkHookBinding({ ...definition, ...change }, queued, authority), { code: "HookBindingStale" });
    }
    for (const change of [{ permissionEpoch: "8" }, { eventRevision: 2 }, { operationId: queued.invocationId }]) {
        assert.throws(() => checkHookBinding(definition, queued, { ...authority, ...change }), { code: "HookBindingStale" });
    }
    assert.throws(() => checkHookBinding(definition, queued, { ...authority, grantedCapabilities: [] }), { code: "PermissionDenied" });
    for (const id of ["hook-invocation-allow", "hook-invocation-unknown", "hook-invocation-denied"]) {
        const settled = decodeContract("HookInvocation", JSON.stringify(sample(id)));
        assert.throws(() => checkHookBinding(definition, settled, authority), { code: "OperationConflict" });
    }
});
