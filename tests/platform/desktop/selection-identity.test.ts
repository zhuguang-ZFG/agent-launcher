import assert from "node:assert/strict";
import { test } from "node:test";
import { SelectionState } from "../../../apps/desktop/src/workbench/selection-state.ts";

const target = (overrides: Partial<{ resourceId: string; revision: number; cursor: string }> = {}) => ({
    resourceId: "project:demo", revision: 3, cursor: "cursor-a", ...overrides,
});

function deferred<T>() {
    let resolve!: (value: T) => void;
    const promise = new Promise<T>((done) => { resolve = done; });
    return { promise, resolve };
}

test("F12.6 a late response for the previous object never overwrites the new selection", async () => {
    const state = new SelectionState<string>(target());
    const slow = deferred<any>();
    const pending = state.load(() => slow.promise);
    state.select(target({ revision: 4, cursor: "cursor-b" }));
    slow.resolve({ kind: "value", selection: target(), value: "old-body" });
    assert.deepEqual(await pending, { state: "late" });
    assert.equal(state.value, null);
    assert.equal(state.approvalAvailable, false);

    const applied = await state.load(async (selection) => ({ kind: "value", selection, value: "new-body" }));
    assert.deepEqual(applied, { state: "applied", value: "new-body" });
    assert.equal(state.value, "new-body");
    assert.equal(state.approvalAvailable, true);
});

test("F12.6 same resource with a new revision or cursor counts as a different object", async () => {
    const state = new SelectionState<string>(target());
    const slow = deferred<any>();
    const pending = state.load(() => slow.promise);
    state.select(target({ revision: 4 }));
    slow.resolve({ kind: "value", selection: target({ revision: 4 }), value: "x" });
    assert.deepEqual(await pending, { state: "late" });
    const cursorSlow = deferred<any>();
    const cursorPending = state.load(() => cursorSlow.promise);
    state.select(target({ revision: 4, cursor: "cursor-b" }));
    cursorSlow.resolve({ kind: "value", selection: target({ revision: 4 }), value: "y" });
    assert.deepEqual(await cursorPending, { state: "late" });
    assert.equal(state.value, null);
});

test("F12.6 a response carrying a mismatched selection is discarded", async () => {
    const state = new SelectionState<string>(target());
    const result = await state.load(async () => ({ kind: "value", selection: target({ revision: 9 }), value: "forged" }));
    assert.deepEqual(result, { state: "late" });
    assert.equal(state.value, null);
    assert.equal(state.approvalAvailable, false);
});

test("F12.6 an expired cursor requires the service snapshot and hides approvals", async () => {
    const state = new SelectionState<string>(target());
    const stale = await state.load(async (selection) => ({ kind: "cursor-stale", selection }));
    assert.deepEqual(stale, { state: "recovering" });
    assert.equal(state.recovering, true);
    assert.equal(state.approvalAvailable, false);
    assert.equal(state.value, null);

    assert.equal(state.restore({ selection: target({ revision: 2 }), value: "other-object" }), false);
    assert.equal(state.approvalAvailable, false);
    assert.equal(state.restore({ selection: target(), value: "restored" }), true);
    assert.equal(state.approvalAvailable, true);
    assert.equal(state.value, "restored");
    assert.equal(state.recovering, false);
});

test("F12.6 selecting another object abandons a snapshot recovery", async () => {
    const state = new SelectionState<string>(target());
    await state.load(async (selection) => ({ kind: "cursor-stale", selection }));
    assert.equal(state.recovering, true);
    state.select(target({ resourceId: "project:other" }));
    assert.equal(state.recovering, false);
    assert.equal(state.restore({ selection: target(), value: "stale-recovery" }), false);
    assert.equal(state.approvalAvailable, false);
});

test("F12.6 a failing load keeps the view empty instead of constructing approvals", async () => {
    const state = new SelectionState<string>(target());
    await assert.rejects(state.load(async () => { throw new Error("service unavailable"); }), /service unavailable/);
    assert.equal(state.value, null);
    assert.equal(state.approvalAvailable, false);
    assert.equal(state.recovering, false);
});

test("F12.6 disposed views ignore late values and snapshots", async () => {
    const state = new SelectionState<string>(target());
    const slow = deferred<any>();
    const pending = state.load(() => slow.promise);
    state.dispose();
    slow.resolve({ kind: "value", selection: target(), value: "late" });
    assert.deepEqual(await pending, { state: "late" });
    assert.equal(state.value, null);
    assert.equal(state.approvalAvailable, false);
    assert.equal(state.restore({ selection: target(), value: "snapshot" }), false);
});

test("F12.6 the selection identity is validated and frozen", () => {
    assert.throws(() => new SelectionState<string>({ resourceId: "", revision: 1 }), /resource id/);
    assert.throws(() => new SelectionState<string>({ resourceId: "x", revision: 1.5 }), /revision/);
    const source = { resourceId: "project:demo", revision: 1 };
    const state = new SelectionState<string>(source);
    source.revision = 7;
    assert.equal(state.selection.revision, 1);
    assert.equal(Object.isFrozen(state.selection), true);
});
