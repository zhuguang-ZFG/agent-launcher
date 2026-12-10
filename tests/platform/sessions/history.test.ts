// F07 会话历史索引：分页游标过期、受权过滤、rename/archive 的 revision CAS、同操作回执与索引重建。

import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { DatabaseSync } from "node:sqlite";
import test, { type TestContext } from "node:test";
import { pathToFileURL } from "node:url";
import type { EventCursor, ProjectRootBinding, Uuid } from "../../../packages/contracts/src/index.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import { SessionService } from "../../../packages/workspace-service/src/sessions.ts";

const userSid = "S-1-5-21-1-2-3-1001";
const binding = { rootId: "172f6310-4569-435d-9a22-c88dd4cc6f17", restoreGeneration: "44444444-4444-4444-8444-444444444444", userSid };
const projectA = "aaaaaaaa-1111-4111-8111-111111111111";
const projectB = "bbbbbbbb-2222-4222-8222-222222222222";
const targetA = "cccccccc-3333-4333-8333-333333333333";
const targetB = "dddddddd-4444-4444-8444-444444444444";

function setup(t: TestContext) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-f07-history-"));
    const path = join(directory, "sessions.sqlite");
    const stores: SessionEventStore[] = [];
    const start = () => {
        const store = SessionEventStore.create(path, binding);
        stores.push(store);
        return store;
    };
    const reopen = () => {
        const store = SessionEventStore.open(path, binding);
        stores.push(store);
        return store;
    };
    t.after(() => {
        for (const store of stores) {
            try { store.close(); } catch { /* already closed as a crash simulation */ }
        }
        rmSync(directory, { recursive: true, force: true });
    });
    return { path, start, reopen };
}

const sleep = (ms: number) => new Promise(resolve => setTimeout(resolve, ms));

function openSession(store: SessionEventStore,
    attributes: { projectId?: string; targetId?: string; title?: string } = {}): Uuid {
    const sessionId = randomUUID();
    store.createSession(sessionId, attributes);
    store.append(sessionId, [{ kind: "ready", payload: { revision: 1, phase: "idle" } }]);
    return sessionId;
}

function zeroCursor(store: SessionEventStore, sessionId: Uuid): EventCursor {
    const cursor = store.inspect(sessionId).cursor;
    return { streamId: cursor.streamId, streamEpoch: cursor.streamEpoch, sequence: 0 };
}

test("AP02.06 history pages by stable sort watermark and expires cursors when the index moves", async (t) => {
    const { start } = setup(t);
    const store = start();
    const ids: Uuid[] = [];
    for (let index = 0; index < 3; index++) {
        ids.push(openSession(store, { projectId: projectA, targetId: targetA, title: `会话${index}` }));
        await sleep(10);
    }
    assert.equal(store.historyIndexRevision(), 6);

    const first = store.listHistory({ projectId: projectA, limit: 2 });
    assert.equal(first.historyIndexRevision, 6);
    assert.equal(first.stale, false);
    assert.deepEqual(first.sessions.map(session => session.sessionId), [ids[2], ids[1]]);
    assert.equal(first.sessions[0].title, "会话2");
    assert.equal(first.sessions[0].projectId, projectA);
    assert.equal(first.sessions[0].targetId, targetA);
    assert.equal(first.sessions[0].revision, 1);
    assert.equal(first.sessions[0].archivedAt, undefined);
    assert.ok(first.nextCursor);

    const second = store.listHistory({ projectId: projectA, limit: 2, cursor: first.nextCursor });
    assert.deepEqual(second.sessions.map(session => session.sessionId), [ids[0]]);
    assert.equal(second.nextCursor, undefined);
    assert.equal(second.historyIndexRevision, 6);

    assert.throws(() => store.listHistory({ projectId: projectB, limit: 2, cursor: first.nextCursor }),
        { code: "CursorExpired" });
    assert.throws(() => store.listHistory({ limit: 0 }), { name: "RangeError" });
    assert.throws(() => store.listHistory({ limit: 65 }), { name: "RangeError" });
    assert.throws(() => store.listHistory({ text: "" }), { code: "InvalidContract" });
    assert.throws(() => store.listHistory({ cursor: "not-a-cursor" }), { code: "InvalidContract" });

    await sleep(10);
    store.renameSession(ids[0], { operationId: randomUUID(), expectedRevision: 1, title: "重命名" });
    assert.throws(() => store.listHistory({ projectId: projectA, limit: 2, cursor: first.nextCursor }),
        { code: "CursorExpired" });
    const restarted = store.listHistory({ projectId: projectA, limit: 2 });
    assert.deepEqual(restarted.sessions.map(session => session.sessionId), [ids[0], ids[2]]);
});

test("AP16.02 rename and archive commit revision CAS events behind original operation receipts", (t) => {
    const { start } = setup(t);
    const store = start();
    const sessionId = openSession(store, { projectId: projectA, targetId: targetA });
    const subscription = store.subscribe(sessionId, store.inspect(sessionId).cursor);
    const before = store.historyIndexRevision();
    const operationId = randomUUID();

    const receipt = store.renameSession(sessionId, { operationId, expectedRevision: 1, title: "烧录会话" });
    assert.equal(receipt.state, "succeeded");
    assert.deepEqual(receipt.result, { sessionId, revision: 2, title: "烧录会话" });
    assert.deepEqual(subscription.poll().map(event => event.kind), ["metadata"]);
    assert.equal(store.inspect(sessionId).revision, 2);
    assert.ok(store.historyIndexRevision() > before);
    assert.deepEqual(store.receipt(operationId), receipt);
    assert.equal(store.listHistory({ projectId: projectA }).sessions[0].title, "烧录会话");

    const cursor = store.inspect(sessionId).cursor;
    assert.deepEqual(store.renameSession(sessionId, { operationId, expectedRevision: 1, title: "烧录会话" }), receipt);
    assert.deepEqual(store.inspect(sessionId).cursor, cursor);
    assert.equal(store.inspect(sessionId).revision, 2);
    assert.throws(() => store.renameSession(sessionId, { operationId, expectedRevision: 1, title: "其他标题" }),
        { code: "OperationConflict" });
    assert.throws(() => store.renameSession(sessionId, { operationId: randomUUID(), expectedRevision: 1, title: "过期写" }),
        { code: "SessionRevisionStale" });
    assert.throws(() => store.renameSession(sessionId, { operationId: randomUUID(), expectedRevision: 2, title: "" }),
        { code: "InvalidContract" });
    assert.deepEqual(store.read(sessionId, zeroCursor(store, sessionId)).events.map(event => event.kind),
        ["ready", "metadata"]);
    assert.equal(store.read(sessionId, cursor).events.length, 0);

    const archived = store.setSessionArchived(sessionId, { operationId: randomUUID(), expectedRevision: 2, archived: true });
    assert.equal(archived.state, "succeeded");
    assert.deepEqual(archived.result, { sessionId, revision: 3, archived: true });
    assert.equal(store.listHistory({ projectId: projectA }).sessions.length, 0);
    const included = store.listHistory({ projectId: projectA, includeArchived: true });
    assert.equal(included.sessions.length, 1);
    assert.ok(included.sessions[0].archivedAt);
    assert.equal(included.sessions[0].revision, 3);

    const unarchived = store.setSessionArchived(sessionId, { operationId: randomUUID(), expectedRevision: 3, archived: false });
    assert.deepEqual(unarchived.result, { sessionId, revision: 4, archived: false });
    const visible = store.listHistory({ projectId: projectA }).sessions;
    assert.equal(visible.length, 1);
    assert.equal(visible[0].archivedAt, undefined);

    const other = openSession(store, { projectId: projectA, targetId: targetA });
    assert.throws(() => store.renameSession(other, { operationId, expectedRevision: 1, title: "烧录会话" }),
        { code: "OperationConflict" });
    assert.throws(() => store.renameSession(randomUUID(), { operationId: randomUUID(), expectedRevision: 0, title: "x" }),
        { code: "StateCorrupt" });
});

test("AP12.06 history filters by project, target, title, message text and update date within the data root", async (t) => {
    const { start } = setup(t);
    const store = start();
    const alpha = openSession(store, { projectId: projectA, targetId: targetA, title: "固件烧录检查" });
    await sleep(10);
    const beta = openSession(store, { projectId: projectA, targetId: targetB, title: "串口日志" });
    await sleep(10);
    const gamma = openSession(store, { projectId: projectB, targetId: targetA, title: "其他项目" });
    await sleep(10);

    const attemptId = randomUUID();
    store.append(alpha, [{ kind: "state", attemptId, payload: { revision: 2, phase: "running" } }]);
    store.append(alpha, [{
        kind: "text", attemptId, operationId: randomUUID(),
        payload: { parentPromptOperationId: randomUUID(), messageId: randomUUID(), text: "目标板 MCU 供电异常" },
    }]);

    const sorted = (ids: Uuid[]) => [...ids].sort();
    assert.deepEqual(sorted(store.listHistory({ projectId: projectA }).sessions.map(session => session.sessionId)),
        sorted([alpha, beta]));
    assert.deepEqual(sorted(store.listHistory({ targetId: targetA }).sessions.map(session => session.sessionId)),
        sorted([alpha, gamma]));
    assert.deepEqual(store.listHistory({ projectId: projectA, targetId: targetA }).sessions.map(session => session.sessionId),
        [alpha]);
    assert.deepEqual(store.listHistory({ text: "烧录" }).sessions.map(session => session.sessionId), [alpha]);
    assert.deepEqual(store.listHistory({ text: "MCU 供电" }).sessions.map(session => session.sessionId), [alpha]);
    assert.equal(store.listHistory({ text: "不存在的内容" }).sessions.length, 0);
    assert.equal(store.listHistory({ text: "%" }).sessions.length, 0);
    assert.equal(store.listHistory({ text: "_" }).sessions.length, 0);

    const dated = store.listHistory({ includeArchived: true });
    assert.deepEqual(dated.sessions.map(session => session.sessionId), [alpha, gamma, beta]);
    const [newest, middle, oldest] = dated.sessions;
    assert.deepEqual(store.listHistory({ updatedAfter: middle.updatedAt, includeArchived: true })
        .sessions.map(session => session.sessionId), [newest.sessionId, middle.sessionId]);
    assert.deepEqual(store.listHistory({ updatedBefore: middle.updatedAt, includeArchived: true })
        .sessions.map(session => session.sessionId), [middle.sessionId, oldest.sessionId]);
    assert.deepEqual(store.listHistory({ updatedAfter: oldest.updatedAt, updatedBefore: middle.updatedAt, includeArchived: true })
        .sessions.map(session => session.sessionId), [middle.sessionId, oldest.sessionId]);
    assert.equal(store.listHistory({ updatedAfter: newest.updatedAt, updatedBefore: oldest.updatedAt }).sessions.length, 0);
    assert.throws(() => store.listHistory({ updatedAfter: "2026-13-40T00:00:00.000Z" }), { code: "InvalidContract" });
    assert.throws(() => store.listHistory({ updatedBefore: "yesterday" }), { code: "InvalidContract" });

    const firstPage = store.listHistory({ projectId: projectA, updatedAfter: oldest.updatedAt, limit: 1 });
    assert.equal(firstPage.sessions[0].sessionId, alpha);
    const secondPage = store.listHistory({ projectId: projectA, updatedAfter: oldest.updatedAt, limit: 1, cursor: firstPage.nextCursor });
    assert.equal(secondPage.sessions[0].sessionId, beta);
    assert.throws(() => store.listHistory({ projectId: projectA, updatedAfter: middle.updatedAt, limit: 1,
        cursor: firstPage.nextCursor }), { code: "CursorExpired" });

    store.setSessionArchived(alpha, { operationId: randomUUID(), expectedRevision: 2, archived: true });
    assert.equal(store.listHistory({ text: "MCU 供电" }).sessions.length, 0);
    assert.equal(store.listHistory({ text: "MCU 供电", includeArchived: true }).sessions.length, 1);
});

test("AP02.06 history binds the current root, project and readable sessions", (t) => {
    const { start } = setup(t);
    const store = start();
    const alpha = openSession(store, { projectId: projectA, targetId: targetA, title: "alpha" });
    const beta = openSession(store, { projectId: projectA, targetId: targetB, title: "beta" });
    const gamma = openSession(store, { projectId: projectB, targetId: targetA, title: "gamma" });
    const project: ProjectRootBinding = {
        projectId: projectA,
        worktreeId: "eeeeeeee-5555-4555-8555-555555555555",
        root: "D:\\work\\project-a",
        realPathIdentity: "volume|fileid128:10",
        rootRevision: 3,
        state: "available",
    };
    const access = {
        rootId: binding.rootId,
        restoreGeneration: binding.restoreGeneration,
        userSid,
        project,
        readableSessionIds: [beta, alpha],
    };
    const service = new SessionService(store, {
        start: async () => { throw new Error("history must not start a runtime"); },
        cancel: async () => undefined,
    });

    assert.deepEqual(service.listSessions(access).sessions.map(session => session.sessionId).sort(),
        [alpha, beta].sort());
    assert.deepEqual(service.listSessions({ ...access, readableSessionIds: [alpha, beta, gamma] })
        .sessions.map(session => session.sessionId).sort(), [alpha, beta].sort());
    assert.equal(service.listSessions({ ...access, readableSessionIds: [alpha] }).sessions.length, 1);
    assert.equal(service.listSessions({ ...access, readableSessionIds: [] }).sessions.length, 0);

    const first = service.listSessions(access, { limit: 1 });
    assert.ok(first.nextCursor);
    assert.throws(() => service.listSessions(access, { projectId: projectB }), { code: "OwnerIdentityMismatch" });
    assert.throws(() => service.listSessions({ ...access, rootId: "99999999-9999-4999-8999-999999999999" }),
        { code: "OwnerIdentityMismatch" });
    assert.throws(() => service.listSessions({ ...access, userSid: "S-1-5-21-9-9-9-1002" }),
        { code: "OwnerIdentityMismatch" });
    assert.throws(() => (service.listSessions as unknown as (access?: unknown) => unknown)(undefined),
        { code: "OwnerIdentityMismatch" });
    assert.throws(() => service.listSessions({ ...access, readableSessionIds: [alpha] },
        { limit: 1, cursor: first.nextCursor }), { code: "CursorExpired" });
    assert.throws(() => service.listSessions({ ...access, userSid: "" }), { code: "InvalidContract" });
    assert.throws(() => service.listSessions({ ...access, readableSessionIds: ["not-a-uuid"] }),
        { code: "InvalidContract" });
});

test("AP16.02 the history index rebuilds from the journal after on-disk corruption", (t) => {
    const { path, start, reopen } = setup(t);
    const store = start();
    const first = openSession(store, { projectId: projectA, targetId: targetA, title: "会话一" });
    const second = openSession(store, { projectId: projectB, targetId: targetB, title: "会话二" });
    const attemptId = randomUUID();
    store.append(second, [{ kind: "state", attemptId, payload: { revision: 2, phase: "running" } }]);
    store.append(second, [{
        kind: "text", attemptId, operationId: randomUUID(),
        payload: { parentPromptOperationId: randomUUID(), messageId: randomUUID(), text: "重建索引应保留正文检索" },
    }]);
    store.renameSession(second, { operationId: randomUUID(), expectedRevision: 2, title: "会话二改名" });
    store.setSessionArchived(first, { operationId: randomUUID(), expectedRevision: 1, archived: true });

    const before = store.listHistory({ includeArchived: true });
    assert.equal(before.sessions.length, 2);
    const journal = store.read(second, zeroCursor(store, second)).events;
    const revisionBefore = store.historyIndexRevision();

    const rebuilt = store.rebuildIndex();
    assert.ok(rebuilt > revisionBefore);
    assert.deepEqual(store.listHistory({ includeArchived: true }).sessions, before.sessions);
    assert.deepEqual(store.read(second, zeroCursor(store, second)).events, journal);
    assert.equal(store.listHistory({ text: "正文检索" }).sessions.length, 1);

    const twice = store.rebuildIndex();
    assert.equal(twice, rebuilt + 1);
    assert.deepEqual(store.listHistory({ includeArchived: true }).sessions, before.sessions);

    store.close();
    const raw = new DatabaseSync(pathToFileURL(path).href, { timeout: 0 });
    raw.exec("DELETE FROM session_index; DELETE FROM session_messages; UPDATE index_meta SET revision = revision + 5");
    raw.close();

    const reopened = reopen();
    const stale = reopened.listHistory({ includeArchived: true });
    assert.equal(stale.sessions.length, 0);
    assert.equal(stale.stale, true);
    assert.deepEqual(reopened.sessions().length, 2);
    const recoveredRevision = reopened.rebuildIndex();
    assert.ok(recoveredRevision > stale.historyIndexRevision);
    const recovered = reopened.listHistory({ includeArchived: true });
    assert.equal(recovered.stale, false);
    assert.deepEqual(recovered.sessions, before.sessions);
    assert.equal(reopened.listHistory({ text: "正文检索" }).sessions.length, 1);
});

test("AP02.06 another data root cannot read the index and list reads stay inert", (t) => {
    const { path, start } = setup(t);
    const store = start();
    const sessionId = openSession(store, { projectId: projectA, targetId: targetA, title: "只读检查" });
    const before = store.inspect(sessionId);
    const revision = store.historyIndexRevision();

    store.listHistory({});
    store.listHistory({ text: "只读" });
    assert.deepEqual(store.inspect(sessionId), before);
    assert.equal(store.historyIndexRevision(), revision);
    store.close();

    assert.throws(() => SessionEventStore.open(path, {
        rootId: "99999999-9999-4999-8999-999999999999",
        restoreGeneration: binding.restoreGeneration,
    }), { code: "StateCorrupt" });
});
