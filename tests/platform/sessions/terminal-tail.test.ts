// F07 根停止尾部持久化：真实 SQLite 一次写入、重开读取、幂等重放、冲突与摘要损坏拒绝、v2 账本迁移。

import assert from "node:assert/strict";
import { createHash, randomUUID } from "node:crypto";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { DatabaseSync } from "node:sqlite";
import test, { type TestContext } from "node:test";
import { canonicalize } from "../../../packages/contracts/src/index.ts";
import type { TerminalTarget } from "../../../packages/contracts/src/index.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import { TerminalService } from "../../../packages/workspace-service/src/terminals/service.ts";

const storeBinding = {
    rootId: "172f6310-4569-435d-9a22-c88dd4cc6f17",
    restoreGeneration: "44444444-4444-4444-8444-444444444444",
};

function terminalTarget(): TerminalTarget {
    return {
        rootId: storeBinding.rootId, restoreGeneration: storeBinding.restoreGeneration,
        terminalId: randomUUID(), terminalGeneration: 1, processClaimId: randomUUID(),
    };
}

function open(t: TestContext) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-terminal-tail-"));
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

async function attachedTail(terminals: TerminalService, target: TerminalTarget, chunks: string[]) {
    terminals.attach({
        target: structuredClone(target), cols: 20, rows: 2, lastInputSequence: 0, resizeRevision: 0,
        inputFrozen: false,
        output: (async function* () { for (const chunk of chunks) yield Buffer.from(chunk); })(),
    });
    await terminals.drain(target);
    return terminals.tailSnapshot(target);
}

test("AP12.04 a terminal tail is written once and reads back byte-identical after reopen", async t => {
    const f = open(t);
    const terminals = new TerminalService();
    const target = terminalTarget();
    const tail = await attachedTail(terminals, target, ["hello ", "world"]);
    assert.equal(tail.snapshot.outputCursor.sequence, Buffer.byteLength("hello world"));

    f.store().commitTerminalTail(target, tail);
    // A lost acknowledgement replays the same bytes without rewriting the row.
    f.store().commitTerminalTail(target, tail);
    const record = f.store().readTerminalTail(target);
    assert.ok(record !== undefined);
    assert.deepEqual(record, tail);
    assert.equal(record.screen.main[0].join("").trimEnd(), "hello world");
    assert.equal(record.snapshot.screenStateRef.digest,
        createHash("sha256").update(canonicalize(record.screen)).digest("hex"));

    const reopened = f.reopen();
    assert.deepEqual(reopened.readTerminalTail(target), tail);
});

test("AP12.04 a different tail for the same target is rejected without changing the original", async t => {
    const f = open(t);
    const terminals = new TerminalService();
    const target = terminalTarget();
    const tail = await attachedTail(terminals, target, ["original"]);
    f.store().commitTerminalTail(target, tail);

    const screenOnly = structuredClone(tail.screen);
    screenOnly.main[0][0] = screenOnly.main[0][0] === "x" ? "y" : "x";
    assert.throws(() => f.store().commitTerminalTail(target, { snapshot: tail.snapshot, screen: screenOnly }),
        { code: "StateCorrupt" });

    const changedScreen = structuredClone(screenOnly);
    const changedDigest = createHash("sha256").update(canonicalize(changedScreen)).digest("hex");
    const changedSnapshot = structuredClone(tail.snapshot);
    changedSnapshot.screenStateRef = { id: target.terminalId, digest: changedDigest };
    assert.throws(() => f.store().commitTerminalTail(target, { snapshot: changedSnapshot, screen: changedScreen }),
        { code: "OperationConflict" });

    assert.deepEqual(f.store().readTerminalTail(target), tail);
});

test("AP12.04 a terminal tail with a modified screen payload is StateCorrupt", async t => {
    const f = open(t);
    const terminals = new TerminalService();
    const target = terminalTarget();
    const tail = await attachedTail(terminals, target, ["tamper"]);
    f.store().commitTerminalTail(target, tail);

    f.store().close();
    const raw = new DatabaseSync(f.path);
    try {
        raw.prepare("UPDATE terminal_tails SET screen = ?").run("{}");
    } finally {
        raw.close();
    }
    const reopened = f.reopen();
    assert.throws(() => reopened.readTerminalTail(target), { code: "StateCorrupt" });
});

test("AP12.04 a schema v2 session ledger gains the terminal tail table without losing sessions", async t => {
    const f = open(t);
    f.store().close();
    const raw = new DatabaseSync(f.path);
    try {
        raw.exec("DROP TABLE terminal_tails; UPDATE meta SET schema_version = 2 WHERE id = 1");
    } finally {
        raw.close();
    }

    const reopened = SessionEventStore.open(f.path, storeBinding);
    try {
        assert.equal(reopened.readTerminalTail(terminalTarget()), undefined);
        const terminals = new TerminalService();
        const target = terminalTarget();
        const tail = await attachedTail(terminals, target, ["migrated"]);
        reopened.commitTerminalTail(target, tail);
        assert.deepEqual(reopened.readTerminalTail(target), tail);
    } finally {
        reopened.close();
    }
});
