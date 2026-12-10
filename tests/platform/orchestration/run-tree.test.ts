// S10-A 最小任务树：真实 SQLite 登记根/子节点、同水位分页、子树取消幂等、重开恢复、
// 摘要损坏拒绝与 v3 账本迁移。

import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { DatabaseSync } from "node:sqlite";
import test, { type TestContext } from "node:test";
import type { EventCursor, TaskRunNode } from "../../../packages/contracts/src/index.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import { TaskRunService } from "../../../packages/workspace-service/src/orchestration/run-tree.ts";

const storeBinding = {
    rootId: "172f6310-4569-435d-9a22-c88dd4cc6f17",
    restoreGeneration: "44444444-4444-4444-8444-444444444444",
};

function registration() {
    return { taskId: randomUUID(), runId: randomUUID(), spawnOperationId: randomUUID() };
}

function open(t: TestContext) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-run-tree-"));
    const path = join(directory, "sessions.sqlite");
    const stores: SessionEventStore[] = [SessionEventStore.create(path, storeBinding)];
    t.after(() => {
        for (const store of stores) {
            try { store.close(); } catch { /* already closed by the test */ }
        }
        rmSync(directory, { recursive: true, force: true });
    });
    return {
        path,
        store: () => stores[stores.length - 1],
        reopen() {
            stores[stores.length - 1].close();
            stores.push(SessionEventStore.open(path, storeBinding));
            return stores[stores.length - 1];
        },
    };
}

test("S10.01 a registered root is an open one-node tree at revision 1", t => {
    const f = open(t);
    const service = new TaskRunService(f.store());
    const root = registration();
    const tree = service.registerRoot(root);

    assert.equal(tree.rootTaskId, root.taskId);
    assert.equal(tree.rootRunId, root.runId);
    assert.equal(tree.rootOperationId, root.spawnOperationId);
    assert.equal(tree.revision, 1);
    assert.deepEqual(tree.cursor, { streamId: tree.treeId, streamEpoch: tree.cursor.streamEpoch, sequence: 1 });
    assert.equal(tree.nodes.items.length, 1);
    const node = tree.nodes.items[0];
    assert.deepEqual(node, {
        taskId: root.taskId, runId: root.runId, parentRunId: null, spawnOperationId: root.spawnOperationId,
        childRunIds: [], operationIds: [], checkpointRefs: [], permissionScopeRefs: [], budgetScopeRefs: [],
        admissionState: "open", cancelEpoch: 0,
    });
    assert.deepEqual(service.tree(tree.treeId), tree);
});

test("S10.02 children link both directions and a closed ancestor refuses new children", t => {
    const f = open(t);
    const service = new TaskRunService(f.store());
    const root = registration();
    const tree = service.registerRoot(root);
    const childRegistration = registration();
    const child = service.registerChild(tree.treeId, { ...childRegistration, parentRunId: root.runId });
    assert.equal(child.revision, 2);
    const grandchildRegistration = { ...registration(), parentRunId: childRegistration.runId };
    const grandchild = service.registerChild(tree.treeId, grandchildRegistration);
    assert.equal(grandchild.revision, 3);

    const items = grandchild.nodes.items;
    assert.deepEqual(items.map(node => node.runId),
        [root.runId, childRegistration.runId, grandchildRegistration.runId]);
    assert.deepEqual(items[0].childRunIds, [childRegistration.runId]);
    assert.deepEqual(items[1].childRunIds, [grandchildRegistration.runId]);

    const canceled = service.cancelRun(tree.treeId, childRegistration.runId);
    assert.equal(canceled.revision, 4);
    assert.throws(() => service.registerChild(tree.treeId, { ...registration(), parentRunId: grandchildRegistration.runId }),
        { code: "ResourceBusy" });
    assert.throws(() => service.registerChild(tree.treeId, { ...registration(), parentRunId: childRegistration.runId }),
        { code: "ResourceBusy" });
    // The root is still open, so siblings remain admissible.
    const sibling = service.registerChild(tree.treeId, { ...registration(), parentRunId: root.runId });
    assert.equal(sibling.revision, 5);
});

test("S10.03 duplicate roots, runs and spawn operations are conflicts", t => {
    const f = open(t);
    const service = new TaskRunService(f.store());
    const treeId = randomUUID();
    const root = registration();
    service.registerRoot({ ...root, treeId });

    assert.throws(() => service.registerRoot({ ...registration(), treeId }), { code: "OperationConflict" });
    assert.deepEqual(service.tree(treeId).nodes.items.length, 1);

    const child = registration();
    service.registerChild(treeId, { ...child, parentRunId: root.runId });
    assert.throws(() => service.registerChild(treeId, { ...registration(), runId: child.runId, parentRunId: root.runId }),
        { code: "OperationConflict" });
    assert.throws(() => service.registerChild(treeId, { ...registration(), spawnOperationId: root.spawnOperationId, parentRunId: root.runId }),
        { code: "OperationConflict" });
    assert.throws(() => service.registerChild(treeId, { ...registration(), parentRunId: randomUUID() }),
        { code: "OperationConflict" });
    assert.throws(() => service.registerChild(randomUUID(), { ...registration(), parentRunId: root.runId }),
        { code: "OperationConflict" });
    assert.equal(service.tree(treeId).revision, 2);
});

test("S10.04 cancel closes exactly the subtree and replays without a revision bump", t => {
    const f = open(t);
    const service = new TaskRunService(f.store());
    const root = registration();
    const tree = service.registerRoot(root);
    const branch = registration();
    service.registerChild(tree.treeId, { ...branch, parentRunId: root.runId });
    const leaf = registration();
    service.registerChild(tree.treeId, { ...leaf, parentRunId: branch.runId });
    const other = registration();
    service.registerChild(tree.treeId, { ...other, parentRunId: root.runId });

    const canceled = service.cancelRun(tree.treeId, branch.runId);
    assert.equal(canceled.revision, 5);
    const byRun = new Map(canceled.nodes.items.map(node => [node.runId, node]));
    assert.deepEqual(byRun.get(branch.runId)?.admissionState, "closed");
    assert.deepEqual(byRun.get(branch.runId)?.cancelEpoch, 1);
    assert.deepEqual(byRun.get(leaf.runId)?.admissionState, "closed");
    assert.deepEqual(byRun.get(leaf.runId)?.cancelEpoch, 1);
    assert.deepEqual(byRun.get(other.runId)?.admissionState, "open");
    assert.deepEqual(byRun.get(other.runId)?.cancelEpoch, 0);
    assert.deepEqual(byRun.get(root.runId)?.admissionState, "open");

    const replay = service.cancelRun(tree.treeId, branch.runId);
    assert.equal(replay.revision, canceled.revision);
    assert.deepEqual(replay.nodes.items, canceled.nodes.items);

    const closedRoot = service.cancelRun(tree.treeId, root.runId);
    assert.equal(closedRoot.revision, 6);
    for (const node of closedRoot.nodes.items) {
        assert.equal(node.admissionState, "closed");
        assert.equal(node.cancelEpoch, 1);
    }
});

test("S10.05 later nodes are frozen into an artifact page at the same cursor", t => {
    const f = open(t);
    const service = new TaskRunService(f.store());
    const root = registration();
    const tree = service.registerRoot(root);
    const children = [registration(), registration(), registration()];
    for (const child of children) service.registerChild(tree.treeId, { ...child, parentRunId: root.runId });

    const page = service.tree(tree.treeId, 2);
    assert.equal(page.revision, 4);
    assert.deepEqual(page.nodes.items.map(node => node.runId), [root.runId, children[0].runId]);
    assert.deepEqual(page.cursor, { streamId: tree.treeId, streamEpoch: tree.cursor.streamEpoch, sequence: 4 });
    const next = page.nodes.nextPage;
    assert.ok(next !== undefined);
    assert.deepEqual(next.atCursor, page.cursor);

    const stored = f.store().page(next.ref, next.digest) as unknown as { items: TaskRunNode[]; atCursor: EventCursor };
    assert.deepEqual(stored.atCursor, page.cursor);
    assert.deepEqual(stored.items.map(node => node.runId), [children[1].runId, children[2].runId]);
    assert.throws(() => f.store().page(next.ref, "0".repeat(64)), { code: "StateCorrupt" });
});

test("S10.06 a reopened ledger returns the identical tree at the same watermark", t => {
    const f = open(t);
    const service = new TaskRunService(f.store());
    const root = registration();
    const tree = service.registerRoot(root);
    service.registerChild(tree.treeId, { ...registration(), parentRunId: root.runId });
    const before = service.tree(tree.treeId);

    const reopened = f.reopen();
    const after = new TaskRunService(reopened).tree(tree.treeId);
    assert.deepEqual(after, before);
    assert.equal(after.cursor.sequence, after.revision);
});

test("S10.07 a task tree with a mismatched checksum is StateCorrupt", t => {
    const f = open(t);
    const service = new TaskRunService(f.store());
    const tree = service.registerRoot(registration());

    f.store().close();
    const raw = new DatabaseSync(f.path);
    try {
        raw.prepare("UPDATE task_trees SET checksum = ? WHERE tree_id = ?").run("0".repeat(64), tree.treeId);
    } finally {
        raw.close();
    }
    assert.throws(() => new TaskRunService(f.reopen()).tree(tree.treeId), { code: "StateCorrupt" });
});

test("S10.08 a parent accepts at most 64 children and rejects the next one", t => {
    const f = open(t);
    const service = new TaskRunService(f.store());
    const root = registration();
    const tree = service.registerRoot(root);
    for (let index = 0; index < 64; index++) {
        service.registerChild(tree.treeId, { ...registration(), parentRunId: root.runId });
    }
    const full = service.tree(tree.treeId);
    assert.equal(full.nodes.items[0].childRunIds.length, 64);
    assert.equal(full.revision, 65);
    assert.throws(() => service.registerChild(tree.treeId, { ...registration(), parentRunId: root.runId }),
        { code: "ResourceBusy" });
    const unchanged = service.tree(tree.treeId);
    assert.equal(unchanged.revision, 65);
    assert.equal(unchanged.nodes.items[0].childRunIds.length, 64);
});

test("S10.09 a schema v3 ledger gains the task tree table", t => {
    const f = open(t);
    f.store().close();
    const raw = new DatabaseSync(f.path);
    try {
        raw.exec("DROP TABLE task_trees; UPDATE meta SET schema_version = 3 WHERE id = 1");
    } finally {
        raw.close();
    }

    const reopened = f.reopen();
    const service = new TaskRunService(reopened);
    const tree = service.registerRoot(registration());
    const stored = service.tree(tree.treeId);
    assert.equal(stored.revision, 1);
    assert.equal(stored.nodes.items.length, 1);
});
