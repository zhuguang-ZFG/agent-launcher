import { DatabaseSync } from "node:sqlite";
import { generateKeyPairSync } from "node:crypto";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
const inputSha256 = "b".repeat(64);
import assert from "node:assert/strict";
import { test } from "node:test";
import { E19DispatchPool } from "../../../packages/workspace-service/src/executors/pool.ts";

const nodes = [
    { id: "vps-a", capabilities: ["kicad-erc", "firmware"], available: true, productAdmitted: true, activeTasks: 0, maxTasks: 1 },
    { id: "vps-b", capabilities: ["firmware"], available: true, productAdmitted: false, activeTasks: 0, maxTasks: 1 },
];

test("tenant task IDs migrate without losing outstanding reservations", t => {
    const database = new DatabaseSync(":memory:");
    t.after(() => database.close());
    database.exec(`CREATE TABLE IF NOT EXISTS e19_queue (
            sequence INTEGER PRIMARY KEY, id TEXT UNIQUE NOT NULL, tenantId TEXT NOT NULL,
            capability TEXT NOT NULL, inputSha256 TEXT NOT NULL, executorId TEXT, runId TEXT UNIQUE,
            state TEXT NOT NULL CHECK(state IN ('queued','dispatched','completed'))
        ) STRICT;
        CREATE INDEX e19_state ON e19_queue(state,sequence)`);
    database.prepare("INSERT INTO e19_queue VALUES(7,'build-1','alice','firmware',?,'vps-a','old','dispatched')").run(inputSha256);
    const pool = new E19DispatchPool(nodes, { database, productDispatchEnabled: true, verifyCompletion: (d,r) => d.runId === r });
    const task = { id: "build-1", inputSha256, tenantId: "bob", capability: "firmware" };
    assert.equal(pool.enqueue(task).sequence, 8);
    assert.throws(() => pool.enqueue(task), /UNIQUE/);
    assert.equal(pool.complete("bob", task.id, "old"), false);
    assert.equal(pool.dispatchNext(), undefined);
    assert.equal(pool.complete("alice", task.id, "old"), true);
    assert.equal(pool.dispatchNext()?.tenantId, "bob");
    assert.equal(pool.complete("bob", task.id, "old"), false);
});

test("tenant queue upgrade keeps both tenants and never invents a legacy binding", t => {
    const database = new DatabaseSync(":memory:");
    t.after(() => database.close());
    database.exec(`CREATE TABLE e19_queue (
        sequence INTEGER PRIMARY KEY, id TEXT NOT NULL, tenantId TEXT NOT NULL,
        capability TEXT NOT NULL, inputSha256 TEXT NOT NULL, executorId TEXT, runId TEXT UNIQUE,
        state TEXT NOT NULL CHECK(state IN ('queued','dispatched','completed')), UNIQUE(tenantId,id)
    ) STRICT`);
    database.prepare("INSERT INTO e19_queue VALUES(1,'build','alice','firmware',?,'vps-a','active','dispatched'),(2,'build','bob','firmware',?,NULL,NULL,'queued')")
        .run(inputSha256, inputSha256);
    const pool = new E19DispatchPool(nodes, { database, productDispatchEnabled: true });
    assert.equal(pool.assignment("alice", "build")?.runId, "active");
    assert.equal(pool.dispatchNext(), undefined);
    assert.deepEqual(pool.snapshot().map(row => [row.tenantId, row.state]), [["alice", "dispatched"], ["bob", "queued"]]);
    assert.equal(database.prepare("SELECT bindingSha256 FROM e19_queue WHERE runId='active'").get()?.bindingSha256, null);
});

test("E19 disabled fails closed without creating a dispatch", () => {
    const pool = new E19DispatchPool(nodes);
    pool.enqueue({ inputSha256, id: "t1", tenantId: "tenant-a", capability: "kicad-erc" });
    assert.equal(pool.dispatchNext(), undefined);
    assert.equal(pool.snapshot()[0].state, "queued");
});

test("E19 cannot reserve a managed run without a completion authority", async () => {
    const pool = new E19DispatchPool(nodes, { productDispatchEnabled: true, verifyCompletion: () => true });
    pool.enqueue({ inputSha256, id: "t1", tenantId: "tenant-a", capability: "firmware" });
    assert.equal(await pool.runNext(async () => assert.fail("no trusted completion key")), undefined);
    assert.equal(pool.snapshot()[0].state, "queued");
});

test("dispatch selects one admitted capable node and requires no per-task confirmation", () => {
    const pool = new E19DispatchPool(nodes, { productDispatchEnabled: true, verifyCompletion: (d, r) => d.runId === r });
    pool.enqueue({ inputSha256, id: "t1", tenantId: "tenant-a", capability: "firmware" });
    const decision = pool.dispatchNext();
    assert.deepEqual(decision, { runId: decision?.runId, inputSha256, taskId: "t1", tenantId: "tenant-a", executorId: "vps-a", capability: "firmware", state: "dispatched", userConfirmationRequired: false });
});

test("a build and circuit worker leaves queries for a compatible consumer", async () => {
    const completionAuthority = { publicKey: generateKeyPairSync("ed25519").publicKey, proofFor: async () => undefined };
    const pool = new E19DispatchPool([{ ...nodes[0], capabilities: ["query"] }], { productDispatchEnabled: true, completionAuthority });
    pool.enqueue({ id: "lookup", inputSha256, tenantId: "alice", capability: "query" });
    assert.equal(await pool.runNext(async () => assert.fail("unexpected reservation")), undefined);
    assert.equal(pool.dispatchNext()?.taskId, "lookup");
});

test("one node cannot exceed capacity and a task is never split", () => {
    const pool = new E19DispatchPool(nodes, { productDispatchEnabled: true, verifyCompletion: (d, r) => d.runId === r });
    pool.enqueue({ inputSha256, id: "t1", tenantId: "tenant-a", capability: "firmware" });
    pool.enqueue({ inputSha256, id: "t2", tenantId: "tenant-a", capability: "firmware" });
    assert.equal(pool.dispatchNext()?.executorId, "vps-a");
    assert.equal(pool.dispatchNext(), undefined);
    pool.complete("tenant-a", "t1", pool.assignment("tenant-a", "t1")?.runId);
    assert.equal(pool.snapshot().find((task) => task.id === "t1")?.state, "completed");
    assert.equal(pool.dispatchNext()?.taskId, "t2");
});

test("invalid executor identities and capacities are rejected before dispatch", () => {
    assert.throws(() => new E19DispatchPool([
        { id: "", capabilities: [], available: true, productAdmitted: true, activeTasks: 0, maxTasks: 1 },
    ]), /unique and non-empty/u);
    assert.throws(() => new E19DispatchPool([
        { id: "vps-a", capabilities: [], available: true, productAdmitted: true, activeTasks: 2, maxTasks: 1 },
    ]), /invalid capacity/u);
});

test("JD first, US fallback, reservations survive restart until verified once", t => {
    const dir = mkdtempSync(join(tmpdir(), "queue-"));
    const file = join(dir, "test.db");
    const a = new DatabaseSync(file);
    const b = new DatabaseSync(file);
    t.after(() => { b.close(); rmSync(dir, { recursive: true }); });
    const fleet = ["us", "jdcloud", "aaa"].map(id => ({ ...nodes[0], id }));
    const open = (database: DatabaseSync) => new E19DispatchPool(fleet, { database, perTenantLimit: 1,
        productDispatchEnabled: true, verifyCompletion: (d, r) => d.runId === r });
    const pool = open(a);
    for (const id of ["a1", "a2", "b1"]) pool.enqueue({ inputSha256, id, tenantId: id[0], capability: "firmware" });
    const first = pool.dispatchNext()!;
    assert.equal(first.executorId, "jdcloud");
    a.exec("BEGIN IMMEDIATE");
    const other = open(b);
    assert.throws(() => other.dispatchNext(), /locked/);
    a.exec("ROLLBACK");
    a.close();
    assert.deepEqual(other.assignment("a", "a1"), first);
    assert.equal(other.dispatchNext()?.executorId, "us");
    assert.equal(other.complete("b", "a1", first.runId), false);
    assert.equal(other.complete("a", "a1", "stale"), false);
    assert.equal(other.dispatchNext(), undefined);
    assert.equal(other.complete("a", "a1", first.runId), true);
    assert.equal(other.complete("a", "a1", first.runId), false);
    assert.equal(other.dispatchNext()?.taskId, "a2");
});
