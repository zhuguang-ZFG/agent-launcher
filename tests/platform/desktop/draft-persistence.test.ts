import assert from "node:assert/strict";
import { test } from "node:test";
import {
    DraftSession,
    type DraftClock,
    type DraftSnapshot,
    type DraftStorage,
} from "../../../apps/desktop/src/features/agent/draft-store.ts";

class MemoryStorage implements DraftStorage {
    readonly saved: DraftSnapshot[] = [];
    stored: DraftSnapshot | null = null;
    failNext = 0;

    async save(_key: string, snapshot: DraftSnapshot, expectedRevision: number | null): Promise<boolean> {
        if (this.failNext > 0) {
            this.failNext -= 1;
            throw new Error("disk unavailable");
        }
        if ((this.stored?.revision ?? null) !== expectedRevision) return false;
        this.stored = snapshot;
        this.saved.push(snapshot);
        return true;
    }

    async load(): Promise<DraftSnapshot | null> {
        return this.stored;
    }

    async clear(): Promise<void> {
        this.stored = null;
    }
}

class ManualClock implements DraftClock {
    readonly pending = new Map<number, { callback: () => void; ms: number }>();
    #next = 0;

    setTimeout(callback: () => void, ms: number): unknown {
        const id = ++this.#next;
        this.pending.set(id, { callback, ms });
        return id;
    }

    clearTimeout(handle: unknown): void {
        this.pending.delete(handle as number);
    }

    advance(): void {
        for (const [id, { callback }] of [...this.pending]) {
            this.pending.delete(id);
            callback();
        }
    }
}

const settle = () => new Promise<void>((resolve) => setImmediate(resolve));

test("F12.5 edits persist with a 500ms debounce and only the latest snapshot is written", async () => {
    const storage = new MemoryStorage();
    const clock = new ManualClock();
    const session = new DraftSession({ key: "prompt:demo", storage, clock });
    session.edit({ text: "first" });
    session.edit({ text: "second", attachments: ["artifact:a"] });
    assert.equal(clock.pending.size, 1);
    assert.equal([...clock.pending.values()][0].ms, 500);

    clock.advance();
    await settle();
    assert.equal(storage.saved.length, 1);
    assert.equal(storage.saved[0].text, "second");
    assert.deepEqual(storage.saved[0].attachments, ["artifact:a"]);
    assert.equal(storage.saved[0].revision, 2);

    session.edit({ text: "third" });
    assert.equal(clock.pending.size, 1);
    await session.flush();
    assert.equal(clock.pending.size, 0);
    assert.equal(storage.saved.at(-1)?.text, "third");
    clock.advance();
    await settle();
    assert.equal(storage.saved.length, 2);
});

test("F12.5 a persistence failure keeps the draft and the next edit retries", async () => {
    const storage = new MemoryStorage();
    const clock = new ManualClock();
    const session = new DraftSession({ key: "prompt:demo", storage, clock });
    storage.failNext = 1;
    session.edit({ text: "kept in memory" });
    clock.advance();
    await settle();
    assert.equal(storage.saved.length, 0);
    assert.equal(session.persistError, "disk unavailable");
    assert.equal(session.text, "kept in memory");

    session.edit({ text: "kept in memory" });
    clock.advance();
    await settle();
    assert.equal(session.persistError, null);
    assert.equal(storage.saved.at(-1)?.text, "kept in memory");
});

test("F12.5 restore applies a persisted snapshot once and never auto-submits", async () => {
    const storage = new MemoryStorage();
    storage.stored = Object.freeze({ text: "restored draft", attachments: Object.freeze(["artifact:b"]), revision: 4 });
    const session = new DraftSession({ key: "prompt:demo", storage, clock: new ManualClock() });
    assert.equal(await session.restore(), true);
    assert.equal(session.text, "restored draft");
    assert.deepEqual(session.attachments, ["artifact:b"]);
    assert.equal(session.revision, 4);
    assert.equal(await session.restore(), false);
    assert.equal(session.revision, 4);

    const receipt = { draftRevision: 3, contentDigest: "00000000", text: "other", attachments: [] as string[] };
    assert.equal(session.accept(receipt), "kept");
    assert.equal(session.text, "restored draft");
});

test("F12.5 IME composition never sends and committed text submits afterwards", () => {
    const session = new DraftSession({ key: "prompt:demo", storage: new MemoryStorage(), clock: new ManualClock() });
    session.edit({ text: "ni" });
    session.beginComposition();
    assert.deepEqual(session.submit(), { state: "ime" });
    session.edit({ text: "你好" });
    assert.deepEqual(session.submit(), { state: "ime" });
    session.endComposition();
    const result = session.submit();
    assert.equal(result.state, "frozen");
    if (result.state !== "frozen") return;
    assert.equal(result.submission.text, "你好");
    assert.equal(result.submission.draftRevision, 2);
    assert.equal(session.text, "你好");
});

test("F12.5 an accepted receipt for an edited draft keeps the newer text and attachments", () => {
    const session = new DraftSession({ key: "prompt:demo", storage: new MemoryStorage(), clock: new ManualClock() });
    session.edit({ text: "original", attachments: ["artifact:a"] });
    const frozen = session.submit();
    assert.equal(frozen.state, "frozen");
    if (frozen.state !== "frozen") return;

    session.edit({ text: "original plus" });
    assert.equal(session.accept(frozen.submission), "kept");
    assert.equal(session.text, "original plus");
    assert.deepEqual(session.attachments, ["artifact:a"]);

    session.edit({ attachments: [] });
    assert.equal(session.accept(frozen.submission), "kept");
    assert.equal(session.text, "original plus");
    assert.deepEqual(session.attachments, []);
    assert.equal(session.revision, 3);
});

test("F12.5 only a matching accepted receipt clears the draft and persists the clear", async () => {
    const storage = new MemoryStorage();
    const clock = new ManualClock();
    const session = new DraftSession({ key: "prompt:demo", storage, clock });
    session.edit({ text: "send me", attachments: ["artifact:a"] });
    const frozen = session.submit();
    if (frozen.state !== "frozen") return assert.fail("draft must freeze");

    assert.equal(session.accept({ ...frozen.submission, contentDigest: "ffffffff" }), "kept");
    assert.equal(session.text, "send me");

    assert.equal(session.accept(frozen.submission), "accepted");
    assert.equal(session.text, "");
    assert.deepEqual(session.attachments, []);
    assert.equal(session.revision, 2);
    clock.advance();
    await settle();
    assert.equal(storage.saved.at(-1)?.text, "");
    assert.equal(storage.saved.at(-1)?.revision, 2);
});

test("F12.5 Esc closes only the top layer and leaves the draft untouched", () => {
    const session = new DraftSession({ key: "prompt:demo", storage: new MemoryStorage(), clock: new ManualClock() });
    session.edit({ text: "in progress" });
    session.openLayer("command-palette");
    session.openLayer("approval-card");
    assert.equal(session.closeTop(), "approval-card");
    assert.equal(session.closeTop(), "command-palette");
    assert.equal(session.closeTop(), null);
    assert.equal(session.text, "in progress");
    assert.equal(session.revision, 1);
});

test("AP12.07 identical text and revision in another composer cannot clear this submission", () => {
    const options = { key: "prompt:demo", storage: new MemoryStorage(), clock: new ManualClock() };
    const first = new DraftSession(options);
    const second = new DraftSession(options);
    first.edit({ text: "same" });
    second.edit({ text: "same" });
    const original = first.submit();
    const other = second.submit();
    assert.equal(original.state, "frozen");
    assert.equal(other.state, "frozen");
    assert.equal(second.accept(original.submission), "kept");
    assert.equal(second.text, "same");
    assert.equal(second.submit().state, "busy");
    assert.equal(second.accept(other.submission), "accepted");
    assert.equal(second.text, "");
});

test("AP12.07 rejection allows a manual retry, but duplicate receipts cannot release the retry", () => {
    const session = new DraftSession({ key: "prompt:demo" });
    session.edit({ text: "retry me", attachments: ["artifact:a"] });
    const original = session.submit();
    assert.equal(original.state, "frozen");
    session.reject({ ...original.submission });
    assert.equal(session.submit().state, "busy");

    session.reject(original.submission);
    const retry = session.submit();
    assert.equal(retry.state, "frozen");
    assert.deepEqual(retry.submission, original.submission);
    session.reject(original.submission);
    assert.equal(session.accept(original.submission), "kept");
    assert.equal(session.submit().state, "busy");
    assert.equal(session.accept(retry.submission), "accepted");
});

test("AP12.07 rejection preserves subsequent text and attachment edits across a flush", async () => {
    const storage = new MemoryStorage();
    const session = new DraftSession({ key: "prompt:demo", storage, clock: new ManualClock() });
    session.edit({ text: "original", attachments: ["artifact:a"] });
    const original = session.submit();
    assert.equal(original.state, "frozen");
    session.edit({ text: "newer", attachments: ["artifact:b"] });
    session.reject(original.submission);
    await session.flush();
    assert.deepEqual(storage.stored, { text: "newer", attachments: ["artifact:b"], revision: 2 });
    assert.equal(session.submit().state, "frozen");
});

test("AP12.07 an acknowledgement during composition cannot erase the IME buffer or be reused", () => {
    const session = new DraftSession({ key: "prompt:demo", storage: new MemoryStorage(), clock: new ManualClock() });
    session.edit({ text: "old", attachments: ["artifact:a"] });
    const original = session.submit();
    assert.equal(original.state, "frozen");
    session.beginComposition();
    assert.equal(session.accept(original.submission), "kept");
    session.endComposition();
    const next = session.submit();
    assert.equal(next.state, "frozen");
    assert.equal(session.accept(original.submission), "kept");
    assert.equal(session.text, "old");
    assert.deepEqual(session.attachments, ["artifact:a"]);
    assert.equal(session.accept(next.submission), "accepted");
});

test("AP12.07 editing attachments while pending keeps the new draft without a second send", () => {
    const session = new DraftSession({ key: "prompt:demo", storage: new MemoryStorage(), clock: new ManualClock() });
    session.edit({ text: "message", attachments: ["artifact:a"] });
    const original = session.submit();
    assert.equal(original.state, "frozen");
    session.edit({ attachments: ["artifact:b"] });
    assert.equal(session.submit().state, "busy");
    assert.equal(session.accept(original.submission), "kept");
    assert.equal(session.text, "message");
    assert.deepEqual(session.attachments, ["artifact:b"]);
    assert.equal(session.submit().state, "frozen");
});

test("AP12.07 a pending restore cannot overwrite an edit or IME composition", async () => {
    const storage = new MemoryStorage();
    storage.stored = { text: "stale", attachments: ["old"], revision: 10 };
    for (const composing of [false, true]) {
        const session = new DraftSession({ key: "prompt:demo", storage, clock: new ManualClock() });
        const loading = session.restore();
        if (composing) session.beginComposition();
        else session.edit({ text: "typed", attachments: ["new"] });
        assert.equal(await loading, false);
        assert.equal(session.text, composing ? "" : "typed");
        assert.deepEqual(session.attachments, composing ? [] : ["new"]);
    }
});

test("AP12.07 a slow save of an accepted clear cannot overwrite the next flushed draft", async () => {
    const storage = new MemoryStorage();
    const clock = new ManualClock();
    const session = new DraftSession({ key: "prompt:demo", storage, clock });
    let release!: () => void;
    const delayed = new Promise<void>(resolve => { release = resolve; });
    const save = storage.save.bind(storage);
    storage.save = async (key, snapshot, expectedRevision) => {
        if (snapshot.text === "") await delayed;
        return save(key, snapshot, expectedRevision);
    };
    session.edit({ text: "old" });
    const original = session.submit();
    assert.equal(original.state, "frozen");
    assert.equal(session.accept(original.submission), "accepted");
    clock.advance();
    await settle();
    session.edit({ text: "new" });
    const flushed = session.flush();
    await settle();
    release();
    await flushed;
    await settle();
    assert.equal(storage.stored?.text, "new");
    assert.deepEqual(storage.saved.map(snapshot => snapshot.revision), [2, 3]);
});

test("AP12.07 accepting in a stale window cannot replace a newer saved draft", async () => {
    const storage = new MemoryStorage();
    storage.stored = { text: "original", attachments: ["old"], revision: 10 };
    const options = { key: "prompt:demo", storage, clock: new ManualClock() };
    const first = new DraftSession(options);
    const second = new DraftSession(options);
    await first.restore();
    await second.restore();
    const original = first.submit();
    assert.equal(original.state, "frozen");
    second.edit({ text: "new", attachments: ["new-file"] });
    await second.flush();
    const updated = { text: "new", attachments: ["new-file"], revision: 11 };
    assert.deepEqual(storage.stored, updated);
    first.accept(original.submission);
    await first.flush();
    assert.deepEqual(storage.stored, updated);
    assert.equal(first.persistError, "OperationConflict");
    first.edit({ text: "local" });
    await first.flush();
    assert.deepEqual(storage.stored, updated);
    assert.equal(first.text, "local");
    assert.equal(first.persistError, "OperationConflict");
});

test("AP12.07 flushing during restore leaves the unread draft intact", async () => {
    const storage = new MemoryStorage();
    storage.stored = { text: "previous", attachments: ["file"], revision: 10 };
    const session = new DraftSession({ key: "prompt:demo", storage, clock: new ManualClock() });
    let release!: () => void;
    const delayed = new Promise<void>(resolve => { release = resolve; });
    storage.load = async () => { await delayed; return storage.stored; };
    const loading = session.restore();
    await session.flush();
    release();
    assert.equal(await loading, true);
    assert.equal(session.text, "previous");
    await session.flush();
    assert.equal(storage.saved.length, 0);
});

test("AP12.07 failed restoration keeps existing data and can retry before edits", async () => {
    const storage = new MemoryStorage();
    storage.stored = { text: "previous", attachments: [], revision: 4 };
    const session = new DraftSession({ key: "prompt:demo", storage, clock: new ManualClock() });
    storage.load = async () => { throw new Error("read failed"); };
    assert.equal(await session.restore(), false);
    assert.equal(session.persistError, "read failed");
    await session.flush();
    assert.equal(storage.saved.length, 0);
    storage.load = async () => storage.stored;
    assert.equal(await session.restore(), true);
    assert.equal(session.persistError, null);
    assert.equal(session.text, "previous");
});

test("AP12.07 debounce and flush skip uncommitted IME text and save the final selection", async () => {
    const storage = new MemoryStorage();
    const clock = new ManualClock();
    const options = { key: "prompt:demo", storage, clock };
    const session = new DraftSession(options);
    session.edit({ text: "previous" });
    session.beginComposition();
    session.edit({ text: "previousni" });
    clock.advance();
    await session.flush();
    const reopened = new DraftSession(options);
    assert.equal(await reopened.restore(), true);
    assert.equal(reopened.text, "previous");
    session.edit({ text: "previous你" });
    session.endComposition();
    clock.advance();
    await settle();
    assert.deepEqual(storage.saved.map(snapshot => snapshot.text), ["previous", "previous你"]);
});
