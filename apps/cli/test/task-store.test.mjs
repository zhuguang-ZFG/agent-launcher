// CLI 任务簿：任务 ID 作为稳定身份、按任务 ID 解析、旧记录兼容与损坏拒绝。

import test from "node:test";
import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import {
    createTaskRecord, findTaskRecordByTaskId, readTaskRecord, taskDirectory, taskRecordPath,
} from "../src/task-store.mjs";

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function fixture(t) {
    const root = mkdtempSync(join(tmpdir(), "AgentLauncher-tests-cli-task-store-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    return root;
}

function operationId() {
    return globalThis.crypto.randomUUID();
}

function writeRawRecord(root, record) {
    mkdirSync(taskDirectory(root), { recursive: true });
    writeFileSync(taskRecordPath(root, record.operationId), `${JSON.stringify(record, null, 2)}\n`, "utf-8");
}

test("a new task record mints one stable task id per operation", async t => {
    const root = fixture(t);
    const id = operationId();
    const created = await createTaskRecord(root, id, { commandId: "agent.run" });
    assert.equal(created.applied, true);
    assert.match(created.record.taskId, UUID);
    assert.equal(created.record.operationId, id);

    // 同一 operationId 的重复提交返回原任务，不换任务 ID。
    const replay = await createTaskRecord(root, id, { commandId: "agent.run" });
    assert.equal(replay.applied, false);
    assert.equal(replay.record.taskId, created.record.taskId);

    const other = await createTaskRecord(root, operationId(), { commandId: "agent.run" });
    assert.notEqual(other.record.taskId, created.record.taskId);
});

test("a task id resolves exactly its operation record", async t => {
    const root = fixture(t);
    const id = operationId();
    const created = await createTaskRecord(root, id, { commandId: "agent.run" });
    const found = findTaskRecordByTaskId(root, created.record.taskId);
    assert.equal(found?.operationId, id);
    assert.equal(findTaskRecordByTaskId(root, globalThis.crypto.randomUUID()), undefined);
});

test("legacy records without a task id stay readable by operation", async t => {
    const root = fixture(t);
    const id = operationId();
    writeRawRecord(root, { schemaVersion: 1, operationId: id, state: "accepted" });
    assert.equal(readTaskRecord(root, id)?.state, "accepted");
    assert.equal(findTaskRecordByTaskId(root, globalThis.crypto.randomUUID()), undefined);
});

test("a malformed task id in a record is rejected, not guessed", async t => {
    const root = fixture(t);
    const id = operationId();
    writeRawRecord(root, { schemaVersion: 1, operationId: id, taskId: "not-a-uuid", state: "accepted" });
    assert.throws(() => readTaskRecord(root, id), /任务 ID 无效/);
});
