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

    async save(_key: string, snapshot: DraftSnapshot): Promise<void> {
        if (this.failNext > 0) {
            this.failNext -= 1;
            throw new Error("disk unavailable");
        }
        this.stored = snapshot;
        this.saved.push(snapshot);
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
