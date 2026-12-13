// F09/F11: the read-only Pi history projection keeps a conservative settled
// prefix and never treats an unfinished tail as history.
import assert from "node:assert/strict";
import test from "node:test";
import { projectPiHistory } from "../../../packages/agent-runtime/src/history.ts";
import type { PiHistoryMessage } from "../../../packages/agent-runtime/src/history.ts";

function deepFreeze<T>(value: T): T {
    if (value !== null && typeof value === "object") {
        for (const child of Object.values(value as Record<string, unknown>)) deepFreeze(child);
        Object.freeze(value);
    }
    return value;
}

test("F11 history projection maps a settled prompt prefix", () => {
    const messages: PiHistoryMessage[] = [
        { role: "user", content: "hello" },
        { role: "assistant", stopReason: "stop", content: [{ type: "text", text: "hi there" }] },
    ];
    const projection = projectPiHistory(messages);
    assert.deepEqual(projection.entries, [
        { sequence: 1, role: "user", text: "hello" },
        { sequence: 2, role: "assistant", text: "hi there" },
    ]);
    assert.equal(projection.settledThrough, 2);
    assert.deepEqual(projection.pendingToolCalls, []);
    assert.deepEqual(projection.divergences, []);
});

test("F11 history projection pairs tool calls with their results", () => {
    const messages: PiHistoryMessage[] = [
        { role: "user", content: "read it" },
        { role: "assistant", stopReason: "toolUse", content: [
            { type: "text", text: "reading" },
            { type: "toolCall", id: "call-1", name: "read" },
        ] },
        { role: "toolResult", toolCallId: "call-1", toolName: "read", isError: false,
            content: [{ type: "text", text: "file body" }] },
    ];
    const projection = projectPiHistory(messages);
    assert.deepEqual(projection.entries, [
        { sequence: 1, role: "user", text: "read it" },
        { sequence: 2, role: "assistant", text: "reading" },
        { sequence: 3, role: "tool", toolName: "read", toolCallId: "call-1", toolState: "succeeded",
            text: "file body" },
    ]);
    assert.equal(projection.settledThrough, 3);
    assert.deepEqual(projection.pendingToolCalls, []);
});

test("F11 history projection marks failed tool results and keeps them settled", () => {
    const projection = projectPiHistory([
        { role: "assistant", stopReason: "toolUse", content: [{ type: "toolCall", id: "call-2", name: "write" }] },
        { role: "toolResult", toolCallId: "call-2", toolName: "write", isError: true,
            content: [{ type: "text", text: "denied" }] },
    ]);
    assert.equal(projection.entries[0]!.toolState, "failed");
    assert.equal(projection.entries[0]!.text, "denied");
    assert.equal(projection.settledThrough, 1);
});

test("F11 history projection freezes the prefix when a user turn interleaves an open call", () => {
    const projection = projectPiHistory([
        { role: "user", content: "go" },
        { role: "assistant", stopReason: "toolUse", content: [{ type: "toolCall", id: "call-4", name: "inspect" }] },
        { role: "user", content: "too early" },
    ]);
    assert.deepEqual(projection.entries.map(entry => entry.role), ["user", "tool", "user"]);
    assert.equal(projection.settledThrough, 1);
    assert.deepEqual(projection.divergences, [{ messageIndex: 2, reason: "unpaired-tool-result" }]);
    assert.deepEqual(projection.pendingToolCalls, [{ toolCallId: "call-4", toolName: "inspect" }]);
});

test("F11 history projection stays frozen once an interleaved tail was observed", () => {
    const projection = projectPiHistory([
        { role: "user", content: "go" },
        { role: "assistant", stopReason: "toolUse", content: [{ type: "toolCall", id: "call-5", name: "inspect" }] },
        { role: "user", content: "too early" },
        { role: "toolResult", toolCallId: "call-5", toolName: "inspect", isError: false, content: [] },
        { role: "user", content: "next" },
    ]);
    assert.deepEqual(projection.entries.map(entry => entry.role), ["user", "tool", "user", "user"]);
    assert.equal(projection.entries[1]!.toolState, "succeeded");
    assert.equal(projection.settledThrough, 1);
    assert.deepEqual(projection.divergences, [{ messageIndex: 2, reason: "unpaired-tool-result" }]);
});

test("F11 history projection rejects duplicate tool call ids without settling past them", () => {
    const projection = projectPiHistory([
        { role: "user", content: "go" },
        { role: "assistant", stopReason: "toolUse", content: [{ type: "toolCall", id: "dup", name: "inspect" }] },
        { role: "assistant", stopReason: "toolUse", content: [{ type: "toolCall", id: "dup", name: "inspect" }] },
        { role: "toolResult", toolCallId: "dup", toolName: "inspect", isError: false, content: [] },
    ]);
    // user, first call (closed by the result), duplicate call (stays pending)
    assert.deepEqual(projection.entries.map(entry => entry.toolState),
        [undefined, "succeeded", "pending"]);
    assert.equal(projection.settledThrough, 1);
    assert.deepEqual(projection.divergences, [{ messageIndex: 2, reason: "unpaired-tool-result" }]);
});

test("F11 history projection never settles an unpaired trailing tool call", () => {
    const projection = projectPiHistory([
        { role: "user", content: "go" },
        { role: "assistant", stopReason: "toolUse", content: [{ type: "toolCall", id: "call-3", name: "inspect" }] },
    ]);
    assert.equal(projection.entries.length, 2);
    assert.equal(projection.entries[1]!.toolState, "pending");
    assert.equal(projection.settledThrough, 1);
    assert.deepEqual(projection.pendingToolCalls, [{ toolCallId: "call-3", toolName: "inspect" }]);
    assert.deepEqual(projection.divergences, []);
});

test("F11 history projection rejects a stray tool result and freezes the prefix", () => {
    const projection = projectPiHistory([
        { role: "user", content: "go" },
        { role: "toolResult", toolCallId: "ghost", isError: false, content: [] },
        { role: "user", content: "later" },
    ]);
    assert.deepEqual(projection.entries.map(entry => entry.role), ["user", "user"]);
    assert.equal(projection.settledThrough, 1);
    assert.deepEqual(projection.divergences, [{ messageIndex: 1, reason: "unpaired-tool-result" }]);
});

test("F11 history projection marks incomplete assistant messages as unsettled", () => {
    const projection = projectPiHistory([
        { role: "user", content: "go" },
        { role: "assistant", stopReason: "error", content: [{ type: "text", text: "partial" }] },
        { role: "assistant", stopReason: "toolUse", content: [] },
        { role: "user", content: "retry" },
    ]);
    // The empty toolUse message contributes no entry, but it still blocks settling.
    assert.deepEqual(projection.entries.map(entry => entry.role), ["user", "assistant", "user"]);
    assert.deepEqual(projection.entries[1], { sequence: 2, role: "assistant", text: "partial" });
    assert.equal(projection.settledThrough, 1);
    assert.deepEqual(projection.divergences, [
        { messageIndex: 1, reason: "incomplete-assistant" },
        { messageIndex: 2, reason: "incomplete-assistant" },
    ]);
});

test("F11 history projection ignores unknown roles and malformed entries", () => {
    const projection = projectPiHistory([
        { role: "system", content: "hidden" },
        null as unknown as PiHistoryMessage,
        { role: "user", content: "visible" },
    ]);
    assert.deepEqual(projection.entries, [{ sequence: 1, role: "user", text: "visible" }]);
    assert.equal(projection.settledThrough, 0);
    assert.deepEqual(projection.divergences, [
        { messageIndex: 0, reason: "unknown-role" },
        { messageIndex: 1, reason: "unknown-role" },
    ]);
});

test("F11 history projection rejects non-array input and never mutates its source", () => {
    assert.throws(() => projectPiHistory(null as unknown as PiHistoryMessage[]), { code: "InvalidContract" });
    const messages = deepFreeze<PiHistoryMessage[]>([
        { role: "user", content: [{ type: "text", text: "a" }, { type: "text", text: "b" }] },
        { role: "assistant", stopReason: "stop", content: [{ type: "text", text: "ok" }] },
    ]);
    const first = projectPiHistory(messages);
    const second = projectPiHistory(messages);
    assert.deepEqual(first, second);
    assert.equal(first.entries[0]!.text, "a\nb");
});
