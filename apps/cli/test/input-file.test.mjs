// 受控输入外壳：schemaVersion/requestType/request 校验，错误不回显正文。

import test from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, writeFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { readTypedInput, expectedRequestTypes } from "../src/input-file.mjs";
import { ChipdeckError } from "../src/errors.mjs";

function tempFile(t, content, name = "input.json") {
    const root = mkdtempSync(join(tmpdir(), "AgentLauncher-tests-cli-input-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const file = join(root, name);
    writeFileSync(file, content, "utf-8");
    return file;
}

const valid = JSON.stringify({ schemaVersion: 1, requestType: "MemoryProposal", request: { text: "x" } });

test("CLI25 valid typed input passes the envelope", (t) => {
    const file = tempFile(t, valid);
    const document = readTypedInput(file, "memory.manage", "propose");
    assert.equal(document.requestType, "MemoryProposal");
});

test("CLI25 schemaVersion and requestType mismatches are rejected", (t) => {
    assert.throws(() => readTypedInput(tempFile(t, JSON.stringify({ schemaVersion: 2, requestType: "MemoryProposal", request: {} })), "memory.manage", "propose"), /schemaVersion/);
    assert.throws(() => readTypedInput(tempFile(t, JSON.stringify({ schemaVersion: 1, request: {} })), "memory.manage", "propose"), /requestType/);
    const wrongType = tempFile(t, JSON.stringify({ schemaVersion: 1, requestType: "MemoryChangeRequest", request: {} }));
    assert.throws(() => readTypedInput(wrongType, "memory.manage", "propose"), (error) => error instanceof ChipdeckError && /不匹配/.test(error.message));
});

test("CLI25 request must be an object and file must be readable JSON", (t) => {
    assert.throws(() => readTypedInput(tempFile(t, JSON.stringify({ schemaVersion: 1, requestType: "MemoryProposal", request: [] })), "memory.manage", "propose"), /request 必须是 JSON 对象/);
    assert.throws(() => readTypedInput(tempFile(t, "{broken"), "memory.manage", "propose"), /不是合法 UTF-8 JSON/);
    assert.throws(() => readTypedInput(join(tmpdir(), "definitely-missing-input.json"), "memory.manage", "propose"), /不可读/);
});

test("CLI25 action-specific request types are declared for every structured action", () => {
    assert.deepEqual(expectedRequestTypes("session.mode", "apply"), ["SessionModeChangeRequest"]);
    assert.deepEqual(expectedRequestTypes("embedded.build", "build"), ["SystemBuildRequest"]);
    assert.deepEqual(expectedRequestTypes("model.manage", "test"), ["ModelProbeRequest"]);
    assert.deepEqual(expectedRequestTypes("project.task", "run"), ["HostTaskRequest"]);
    assert.equal(expectedRequestTypes("project.open", undefined), undefined);
});
