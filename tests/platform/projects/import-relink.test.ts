import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import test from "node:test";
import { ProjectService, ProjectServiceError } from "../../../packages/workspace-service/src/projects/index.ts";

function sha(bytes: Uint8Array | string): string {
    return createHash("sha256").update(bytes).digest("hex");
}

function tempDir(prefix: string): string {
    return mkdtempSync(join(realpathSync.native(tmpdir()), prefix));
}

function writeFile(path: string, content: string | Uint8Array): void {
    mkdirSync(join(path, ".."), { recursive: true });
    writeFileSync(path, content);
}

function makeSource(root: string): void {
    mkdirSync(join(root, "src"), { recursive: true });
    mkdirSync(join(root, "include"), { recursive: true });
    mkdirSync(join(root, "node_modules", "pkg"), { recursive: true });
    mkdirSync(join(root, ".git"), { recursive: true });
    writeFile(join(root, "src", "main.c"), "int main(void){return 0;}\n");
    writeFile(join(root, "include", "api.h"), "#pragma once\nint api(void);\n");
    writeFile(join(root, "README.md"), "# Demo\n\n中文路径与内容\n");
    // excluded
    writeFile(join(root, "node_modules", "pkg", "index.js"), "module.exports = 1;\n");
    writeFile(join(root, ".git", "config"), "[core]\n");
}

function hashTree(root: string, files: string[]): Record<string, string> {
    const out: Record<string, string> = {};
    for (const f of files) out[f] = sha(readFileSync(join(root, f)));
    return out;
}

test("importProject snapshots byte-identical files and excludes ignored dirs", async (t) => {
    const root = tempDir("agent-launcher-proj-src-");
    const data = tempDir("agent-launcher-proj-data-");
    t.after(() => { rmSync(root, { recursive: true, force: true }); rmSync(data, { recursive: true, force: true }); });
    makeSource(root);
    const before = hashTree(root, ["src/main.c", "include/api.h", "README.md"]);

    const svc = new ProjectService({ dataRoot: data, now: () => "2026-12-16T00:00:00.000Z" });
    const record = svc.importProject({
        sourceRoot: root,
        name: "demo",
        gitBinding: { worktreePath: root, branch: "main", head: "abcdef1", isDetached: false },
    });

    assert.equal(record.name, "demo");
    assert.equal(record.schemaVersion, 1);
    assert.equal(record.rootRevision, 1);
    assert.equal(record.importedAt, "2026-12-16T00:00:00.000Z");
    assert.equal(record.gitBinding?.branch, "main");
    assert.equal(record.gitBinding?.head, "abcdef1");
    assert.equal(record.gitBinding?.isDetached, false);
    assert.deepEqual(record.snapshot.files.map(f => f.path), ["README.md", "include/api.h", "src/main.c"].sort());
    assert.ok(record.snapshot.excluded.some(p => p.startsWith(".git")));
    assert.ok(record.snapshot.excluded.some(p => p.startsWith("node_modules")));
    assert.equal(record.snapshot.overflow.length, 0);

    // source untouched
    const after = hashTree(root, ["src/main.c", "include/api.h", "README.md"]);
    assert.deepEqual(after, before);

    // snapshot bytes are verifiably identical
    const verify = svc.verifySnapshot(record.projectId);
    assert.deepEqual(verify, { ok: true, checkedFiles: 3 });

    const snapRoot = join(data, "projects", record.projectId, "snapshot");
    assert.equal(sha(readFileSync(join(snapRoot, "src", "main.c"))), before["src/main.c"]);
    assert.equal(sha(readFileSync(join(snapRoot, "include", "api.h"))), before["include/api.h"]);
    assert.equal(sha(readFileSync(join(snapRoot, "README.md"))), before["README.md"]);
});

test("importProject reports overflow and does not register project", async (t) => {
    const root = tempDir("agent-launcher-proj-overflow-src-");
    const data = tempDir("agent-launcher-proj-overflow-data-");
    t.after(() => { rmSync(root, { recursive: true, force: true }); rmSync(data, { recursive: true, force: true }); });
    writeFile(join(root, "big.txt"), "0123456789");

    const svc = new ProjectService({ dataRoot: data });
    assert.throws(
        () => svc.importProject({ sourceRoot: root, maxTotalBytes: 5 }),
        (err: unknown) => err instanceof ProjectServiceError && err.code === "SnapshotOverflow" && Array.isArray((err as ProjectServiceError).details?.overflow) && ((err as ProjectServiceError).details?.overflow as string[]).length === 1,
    );
    assert.deepEqual(svc.list(), []);
    assert.equal(existsSync(join(data, "projects.json")), false);
});

test("reopen reads durable manifest after new service instance", async (t) => {
    const root = tempDir("agent-launcher-proj-reopen-src-");
    const data = tempDir("agent-launcher-proj-reopen-data-");
    t.after(() => { rmSync(root, { recursive: true, force: true }); rmSync(data, { recursive: true, force: true }); });
    makeSource(root);

    const svc1 = new ProjectService({ dataRoot: data, now: () => "2026-12-16T00:00:00.000Z" });
    const imported = svc1.importProject({ sourceRoot: root, name: "demo" });

    const svc2 = new ProjectService({ dataRoot: data, now: () => "2026-12-16T01:00:00.000Z" });
    const reopened = svc2.reopen(imported.projectId);
    assert.equal(reopened.projectId, imported.projectId);
    assert.equal(reopened.sourceRoot, imported.sourceRoot);
    assert.equal(reopened.snapshotDigest, imported.snapshotDigest);
    assert.deepEqual(reopened.snapshot.files, imported.snapshot.files);
    assert.equal(svc2.verifySnapshot(imported.projectId).ok, true);
});

test("relinkProject preserves project id on successful move to same-identity path", async (t) => {
    const root = tempDir("agent-launcher-proj-relink-src-");
    const moved = root + "-moved";
    const data = tempDir("agent-launcher-proj-relink-data-");
    t.after(() => {
        rmSync(root, { recursive: true, force: true });
        rmSync(moved, { recursive: true, force: true });
        rmSync(data, { recursive: true, force: true });
    });
    makeSource(root);

    const svc = new ProjectService({ dataRoot: data, now: () => "2026-12-16T00:00:00.000Z" });
    const imported = svc.importProject({ sourceRoot: root, name: "demo" });
    const beforeStatus = svc.sourceStatus(imported.projectId);
    assert.equal(beforeStatus.exists, true);
    assert.equal(beforeStatus.identityMatches, true);

    // move directory to simulate rename/change disk location while preserving identity on same volume
    // On Windows rename keeps identity for same volume path move.
    // Copy+remove would change identity; use rename.
    rmSync(moved, { recursive: true, force: true });
    // renameSync works across same volume
    await import("node:fs").then(fs => fs.renameSync(root, moved));

    const relinked = svc.relinkProject({ projectId: imported.projectId, newSourceRoot: moved });
    assert.equal(relinked.projectId, imported.projectId);
    assert.equal(relinked.rootRevision, 2);
    assert.equal(canonical(relinked.sourceRoot), canonical(moved));
    assert.equal(relinked.snapshotDigest, imported.snapshotDigest);
    assert.equal(relinked.sourceRealPathIdentity, imported.sourceRealPathIdentity);

    const reopened = new ProjectService({ dataRoot: data }).reopen(imported.projectId);
    assert.equal(reopened.sourceRoot, relinked.sourceRoot);
    assert.equal(reopened.rootRevision, 2);
});

function canonical(p: string): string {
    const real = realpathSync.native(resolve(p));
    return process.platform === "win32" ? real.toLowerCase() : real;
}

test("relinkProject rejects missing path and preserves existing binding", async (t) => {
    const root = tempDir("agent-launcher-proj-relink-missing-src-");
    const data = tempDir("agent-launcher-proj-relink-missing-data-");
    t.after(() => { rmSync(root, { recursive: true, force: true }); rmSync(data, { recursive: true, force: true }); });
    makeSource(root);
    const svc = new ProjectService({ dataRoot: data });
    const imported = svc.importProject({ sourceRoot: root });

    assert.throws(
        () => svc.relinkProject({ projectId: imported.projectId, newSourceRoot: join(root, "nope") }),
        (err: unknown) => err instanceof ProjectServiceError && err.code === "SourceNotFound",
    );

    const unchanged = svc.reopen(imported.projectId);
    assert.equal(unchanged.sourceRoot, imported.sourceRoot);
    assert.equal(unchanged.rootRevision, 1);
    assert.equal(unchanged.snapshotDigest, imported.snapshotDigest);
});

test("relinkProject rejects replaced same-path directory with different identity", async (t) => {
    const root = tempDir("agent-launcher-proj-relink-replaced-src-");
    const data = tempDir("agent-launcher-proj-relink-replaced-data-");
    t.after(() => { rmSync(root, { recursive: true, force: true }); rmSync(data, { recursive: true, force: true }); });
    makeSource(root);
    const svc = new ProjectService({ dataRoot: data });
    const imported = svc.importProject({ sourceRoot: root });

    // Replace directory contents by recreating path (different inode/identity on most FS).
    rmSync(root, { recursive: true, force: true });
    makeSource(root); // same path, recreated

    assert.throws(
        () => svc.relinkProject({ projectId: imported.projectId, newSourceRoot: root }),
        (err: unknown) => err instanceof ProjectServiceError && err.code === "RebindIdentityMismatch",
    );

    const unchanged = svc.reopen(imported.projectId);
    assert.equal(unchanged.rootRevision, 1);
    assert.equal(canonical(unchanged.sourceRoot), canonical(imported.sourceRoot));
});

test("importProject rejects duplicate source identity", async (t) => {
    const root = tempDir("agent-launcher-proj-dup-src-");
    const data = tempDir("agent-launcher-proj-dup-data-");
    t.after(() => { rmSync(root, { recursive: true, force: true }); rmSync(data, { recursive: true, force: true }); });
    makeSource(root);
    const svc = new ProjectService({ dataRoot: data });
    svc.importProject({ sourceRoot: root, name: "one" });
    assert.throws(
        () => svc.importProject({ sourceRoot: root, name: "two" }),
        (err: unknown) => err instanceof ProjectServiceError && err.code === "DuplicateProjectIdentity",
    );
    assert.equal(svc.list().length, 1);
});
