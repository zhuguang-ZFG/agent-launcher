// 本地状态边界：预览摘要核对、提交冻结冲突、损坏文件不覆盖为空。

import test from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, writeFileSync, rmSync, existsSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { savePreview, loadPreview, saveSubmission, loadSubmission, loadProjects, saveProjects, projectsFile } from "../src/state.mjs";
import { ChipdeckError } from "../src/errors.mjs";

function tempRoot() {
    return mkdtempSync(join(tmpdir(), "AgentLauncher-tests-cli-state-"));
}

test("CLI24 preview digest round-trips and stale digests are rejected", (t) => {
    const root = tempRoot();
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const preview = savePreview(root, { dto: { commandId: "project.open", path: "C:\\work\\a" } });
    assert.match(preview.previewId, /^pv_[0-9a-f]{16}$/);
    assert.match(preview.digest, /^sha256:[0-9a-f]{64}$/);
    const loaded = loadPreview(root, preview.previewId, preview.digest);
    assert.deepEqual(loaded.dto, { commandId: "project.open", path: "C:\\work\\a" });
    assert.throws(() => loadPreview(root, preview.previewId, "sha256:00"), (error) => error instanceof ChipdeckError && error.code === "PreviewStale");
    assert.throws(() => loadPreview(root, "pv_missing", preview.digest), (error) => error.code === "PreviewMissing");
});

test("CLI24 identical previews reuse the frozen record", (t) => {
    const root = tempRoot();
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const first = savePreview(root, { dto: { a: 1 } });
    const second = savePreview(root, { dto: { a: 1 } });
    assert.equal(first.previewId, second.previewId);
    assert.equal(first.digest, second.digest);
});

test("CLI24 same operation id with different frozen content conflicts", (t) => {
    const root = tempRoot();
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const id = "123e4567-e89b-42d3-a456-426614174000";
    const { existing } = saveSubmission(root, "rootless", id, { commandId: "project.open", previewId: "pv_1" });
    assert.equal(existing, undefined);
    const stored = loadSubmission(root, "rootless", id);
    assert.equal(stored.frozen.previewId, "pv_1");
    saveSubmission(root, "rootless", id, { commandId: "project.open", previewId: "pv_1" });
    assert.throws(() => saveSubmission(root, "rootless", id, { commandId: "project.open", previewId: "pv_2" }),
        (error) => error instanceof ChipdeckError && error.code === "OperationConflict");
});

test("CLI24 submission claim keeps the winner's Host UUID and never overwrites it", (t) => {
    const root = tempRoot();
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const id = "123e4567-e89b-42d3-a456-426614174000";
    const firstUuid = "123e4567-e89b-42d3-a456-426614174001";
    const secondUuid = "123e4567-e89b-42d3-a456-426614174002";
    const frozen = { commandId: "agent.run", promptDigest: "sha256:aa" };
    const first = saveSubmission(root, "rootless", id, frozen, firstUuid);
    assert.equal(first.existing, undefined);
    assert.equal(first.record.hostSessionId, firstUuid);
    assert.equal(existsSync(`${first.file}.host.json`), false, "new claims must not write a sidecar");

    const second = saveSubmission(root, "rootless", id, frozen, secondUuid);
    assert.ok(second.existing);
    assert.equal(second.record.hostSessionId, firstUuid, "the loser must reuse the winner's UUID");
    assert.equal(loadSubmission(root, "rootless", id).hostSessionId, firstUuid);
});

test("CLI24 corrupt project records are reported, never overwritten", (t) => {
    const root = tempRoot();
    t.after(() => rmSync(root, { recursive: true, force: true }));
    assert.deepEqual(loadProjects(root), { schemaVersion: 1, projects: [] });
    saveProjects(root, { schemaVersion: 1, projects: [{ projectId: "prj_1", path: "C:\\work" }] });
    assert.equal(loadProjects(root).projects.length, 1);

    const file = projectsFile(root);
    writeFileSync(file, "{not json", "utf-8");
    assert.throws(() => loadProjects(root), /不是合法 JSON/);
    assert.equal(readFileSync(file, "utf-8"), "{not json");
    assert.ok(existsSync(file));
    assert.throws(() => saveProjects(root, { schemaVersion: 1, projects: [] }), /不是合法 JSON/);
    assert.equal(readFileSync(file, "utf-8"), "{not json");

    writeFileSync(file, JSON.stringify({ schemaVersion: 99, projects: [] }), "utf-8");
    assert.throws(() => loadProjects(root), /结构不受支持/);
    assert.throws(() => saveProjects(root, { schemaVersion: 1, projects: [] }), /结构不受支持/);
});
