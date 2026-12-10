// F10 Pi 会话写者检查点：真实目录布局、部分 transcript 行、临时文件排除与注册表一致性。

import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { ContractError } from "../../../packages/contracts/src/index.ts";
import { PiSessionCheckpointWriter, piSessionRelativePath } from "../../../packages/agent-runtime/src/checkpoint.ts";
import { CheckpointRegistry } from "../../../packages/workspace-service/src/backup/checkpoint.ts";

function setup(t: TestContext) {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-F10-pi-checkpoint-"));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    return { directory, sessions: join(directory, "sessions") };
}

test("F10 Pi session checkpoint exports complete records and excludes temporary state", (t) => {
    const { directory, sessions } = setup(t);
    const sessionId = randomUUID();
    mkdirSync(join(sessions, "context", sessionId, "snapshots"), { recursive: true });
    mkdirSync(join(sessions, "context", sessionId, "blobs"), { recursive: true });
    writeFileSync(join(sessions, "abc.jsonl"), '{"type":"session"}\n{"type":"message"}\n{"partial":');
    writeFileSync(join(sessions, "abc.model-request.json"), '{"schemaVersion":1}\n');
    writeFileSync(join(sessions, "pending.tmp-123"), "not committed");
    writeFileSync(join(sessions, "writer.lock"), "not a backup file");
    writeFileSync(join(sessions, "context", sessionId, "snapshots", "s.context.json"), '{"schemaVersion":1}\n');
    writeFileSync(join(sessions, "context", sessionId, "blobs", "a".repeat(64)), "sealed");

    const registry = new CheckpointRegistry();
    registry.register(new PiSessionCheckpointWriter({ sessionDirectory: sessions }));
    const capture = registry.capture().captured[0];

    assert.equal(capture.checkpoint.flushAcknowledged, true);
    assert.equal(capture.checkpoint.cursor, capture.checkpoint.journalCommitId);
    assert.deepEqual(capture.checkpoint.immutableFileRefs.map(ref => ref.relativePath), [
        "pi/abc.jsonl",
        "pi/abc.model-request.json",
        `pi/context/${sessionId}/blobs/${"a".repeat(64)}`,
        `pi/context/${sessionId}/snapshots/s.context.json`,
    ]);
    const transcript = capture.files.find(file => file.relativePath === "pi/abc.jsonl");
    assert.ok(transcript);
    assert.equal(Buffer.from(transcript.read()).toString("utf8"),
        '{"type":"session"}\n{"type":"message"}\n', "an unterminated trailing record stays out of the checkpoint");
    assert.ok(capture.files.every(file => !file.relativePath.includes(".tmp-")));
    assert.ok(capture.files.every(file => !file.relativePath.endsWith(".lock")));
    assert.equal(piSessionRelativePath(sessions, join(sessions, "abc.jsonl")), "pi/abc.jsonl");
    assert.throws(() => piSessionRelativePath(sessions, join(directory, "outside.jsonl")), { code: "InvalidInput" });
});

test("F10 Pi session checkpoint fails closed without a session directory", (t) => {
    const { directory } = setup(t);
    assert.throws(
        () => new PiSessionCheckpointWriter({ sessionDirectory: join(directory, "missing") }),
        (error: unknown) => error instanceof ContractError && error.code === "BackupCheckpointUnavailable",
    );
});
