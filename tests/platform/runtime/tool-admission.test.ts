// F09 工具调用准入：只有完整终态 + 完整调用集合 + 当前准入同时满足才交 ToolBroker；
// 截断参数、异常终态/EOF、取消与代际竞争均零新工具执行，重复提交不重复执行。

import assert from "node:assert/strict";
import test from "node:test";
import { ToolCallAdmission } from "../../../packages/agent-runtime/src/tools/bridge.ts";
import type { ToolAdmissionContext } from "../../../packages/agent-runtime/src/tools/bridge.ts";

function context(overrides: Partial<ToolAdmissionContext> = {}): ToolAdmissionContext {
    return { admissionEpoch: 1, currentEpoch: 1, cancelled: false, ...overrides };
}

test("F09 single complete tool executes exactly once", () => {
    const admission = new ToolCallAdmission();
    admission.push({ index: 0, id: "call-1", name: "project.read" });
    admission.push({ index: 0, argumentsDelta: '{"path":' });
    admission.push({ index: 0, argumentsDelta: '"src/main.c"}' });
    admission.terminal("complete");

    const calls = admission.commit(context());
    assert.equal(calls.length, 1);
    assert.equal(calls[0].toolCallId, "call-1");
    assert.equal(calls[0].name, "project.read");
    assert.equal(calls[0].argumentsJson, '{"path":"src/main.c"}');
    assert.deepEqual(calls[0].arguments, { path: "src/main.c" });
    assert.deepEqual(admission.commit(context()), [], "a frame is delivered at most once");
    assert.deepEqual(admission.commit(context({ cancelled: true })), []);
});

test("F09 two complete tools are admitted in index order, each once", () => {
    const admission = new ToolCallAdmission();
    admission.push({ index: 1, id: "call-b", name: "project.inspect" });
    admission.push({ index: 1, argumentsDelta: '{"path":"lib"}' });
    admission.push({ index: 0, id: "call-a", name: "project.read" });
    admission.push({ index: 0, argumentsDelta: '{"path":"src/app.c"}' });
    admission.terminal("complete");

    const calls = admission.commit(context({ admissionEpoch: 7, currentEpoch: 7 }));
    assert.deepEqual(calls.map(call => call.toolCallId), ["call-a", "call-b"]);
    assert.deepEqual(calls.map(call => call.name), ["project.read", "project.inspect"]);
    assert.deepEqual(admission.commit(context({ admissionEpoch: 7, currentEpoch: 7 })), []);
});

test("F09 one complete tool plus one truncated tool executes nothing", () => {
    const admission = new ToolCallAdmission();
    admission.push({ index: 0, id: "call-1", name: "project.read" });
    admission.push({ index: 0, argumentsDelta: '{"path":"a.c"}' });
    admission.push({ index: 1, id: "call-2", name: "project.inspect" });
    admission.push({ index: 1, argumentsDelta: '{"path":"lib"' });
    admission.terminal("complete");
    assert.deepEqual(admission.commit(context()), [], "the whole frame is rejected, not trimmed to the valid call");
});

test("F09 complete JSON followed by an abnormal terminal executes nothing", () => {
    const admission = new ToolCallAdmission();
    admission.push({ index: 0, id: "call-1", name: "project.read" });
    admission.push({ index: 0, argumentsDelta: '{"path":"a.c"}' });
    admission.terminal("aborted");
    assert.deepEqual(admission.commit(context()), []);

    const errored = new ToolCallAdmission();
    errored.push({ index: 0, id: "call-1", name: "project.read" });
    errored.push({ index: 0, argumentsDelta: '{"path":"a.c"}' });
    errored.terminal("error");
    assert.deepEqual(errored.commit(context()), []);

    // 已封存候选后的迟到异常终态同样作废整帧。
    const lateAbort = new ToolCallAdmission();
    lateAbort.push({ index: 0, id: "call-1", name: "project.read" });
    lateAbort.push({ index: 0, argumentsDelta: '{"path":"a.c"}' });
    lateAbort.terminal("complete");
    lateAbort.terminal("aborted");
    assert.deepEqual(lateAbort.commit(context()), []);
});

test("F09 partial JSON then EOF (no terminal) executes nothing", () => {
    const admission = new ToolCallAdmission();
    admission.push({ index: 0, id: "call-1", name: "project.read" });
    admission.push({ index: 0, argumentsDelta: '{"path":"src' });
    assert.deepEqual(admission.commit(context()), [], "EOF without a protocol terminal state cannot admit tools");
});

test("F09 cancel before commit (and cancellation racing commit) executes nothing", () => {
    const admission = new ToolCallAdmission();
    admission.push({ index: 0, id: "call-1", name: "project.read" });
    admission.push({ index: 0, argumentsDelta: '{"path":"a.c"}' });
    admission.terminal("complete");
    assert.deepEqual(admission.commit(context({ cancelled: true })), []);
    // 取消后即使重试提交也不再放行（已锁存丢弃）。
    assert.deepEqual(admission.commit(context({ cancelled: false })), []);

    const raced = new ToolCallAdmission();
    raced.push({ index: 0, id: "call-2", name: "project.read" });
    raced.push({ index: 0, argumentsDelta: "{}" });
    assert.deepEqual(raced.commit(context({ cancelled: true })), [], "cancel wins before the terminal state arrives");
    raced.terminal("complete");
    assert.deepEqual(raced.commit(context()), []);
});

test("F09 admission epoch mismatch executes nothing", () => {
    const admission = new ToolCallAdmission();
    admission.push({ index: 0, id: "call-1", name: "project.read" });
    admission.push({ index: 0, argumentsDelta: '{"path":"a.c"}' });
    admission.terminal("complete");
    assert.deepEqual(admission.commit(context({ admissionEpoch: 2, currentEpoch: 3 })), []);
    assert.deepEqual(admission.commit(context({ admissionEpoch: 3, currentEpoch: 3 })), [], "stale admission is latched");
});

test("F09 malformed or non-object arguments execute nothing", () => {
    for (const argumentsJson of ['{"path": "a.c",}', '{"path": }', "", "[1,2]"]) {
        const admission = new ToolCallAdmission();
        admission.push({ index: 0, id: "call-1", name: "project.read" });
        admission.push({ index: 0, argumentsDelta: argumentsJson });
        admission.terminal("complete");
        assert.deepEqual(admission.commit(context()), [], `arguments ${argumentsJson} must be rejected`);
    }
});

test("F09 missing id/name, conflicting identity and duplicate ids execute nothing", () => {
    const missingName = new ToolCallAdmission();
    missingName.push({ index: 0, id: "call-1" });
    missingName.push({ index: 0, argumentsDelta: "{}" });
    missingName.terminal("complete");
    assert.deepEqual(missingName.commit(context()), []);

    const conflicting = new ToolCallAdmission();
    conflicting.push({ index: 0, id: "call-1", name: "project.read" });
    conflicting.push({ index: 0, name: "project.inspect" });
    conflicting.push({ index: 0, argumentsDelta: "{}" });
    conflicting.terminal("complete");
    assert.deepEqual(conflicting.commit(context()), []);

    const duplicated = new ToolCallAdmission();
    duplicated.push({ index: 0, id: "call-1", name: "project.read", argumentsDelta: "{}" });
    duplicated.push({ index: 1, id: "call-1", name: "project.inspect", argumentsDelta: "{}" });
    duplicated.terminal("complete");
    assert.deepEqual(duplicated.commit(context()), [], "ambiguous tool call ids are rejected");
});

test("F09 arguments split across three deltas are reassembled by concatenation only", () => {
    const admission = new ToolCallAdmission();
    admission.push({ index: 0, id: "call-1", name: "project.inspect" });
    admission.push({ index: 0, argumentsDelta: '{"path":"src",' });
    admission.push({ index: 0, argumentsDelta: '"options":{"depth":' });
    admission.push({ index: 0, argumentsDelta: "2}}" });
    admission.terminal("complete");
    const calls = admission.commit(context());
    assert.equal(calls.length, 1);
    assert.equal(calls[0].argumentsJson, '{"path":"src","options":{"depth":2}}');
    assert.deepEqual(calls[0].arguments, { path: "src", options: { depth: 2 } });
});

test("F09 repeated identical identity deltas are tolerated and empty frames admit nothing", () => {
    const admission = new ToolCallAdmission();
    admission.push({ index: 0, id: "call-1", name: "project.read" });
    admission.push({ index: 0, id: "call-1", name: "project.read" });
    admission.push({ index: 0, argumentsDelta: "{}" });
    admission.terminal("complete");
    assert.equal(admission.commit(context()).length, 1);

    const empty = new ToolCallAdmission();
    empty.terminal("complete");
    assert.deepEqual(empty.commit(context()), []);
});

test("F09 chunks after the terminal state are a protocol violation", () => {
    const admission = new ToolCallAdmission();
    admission.push({ index: 0, id: "call-1", name: "project.read" });
    admission.terminal("complete");
    assert.throws(() => admission.push({ index: 0, argumentsDelta: "{}" }), { code: "InputSequenceMismatch" });
});
