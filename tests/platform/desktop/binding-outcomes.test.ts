import assert from "node:assert/strict";
import { test } from "node:test";
import { RoundLedger } from "../../../apps/desktop/src/features/agent/binding-outcomes.ts";

test("F12.4b applying a new binding leaves the in-flight round on its original binding", () => {
    const ledger = new RoundLedger({ binding: "binding-old" });
    const started = ledger.submit({ mode: "build", text: "改动前草稿" });
    assert.equal(started.state, "in-flight");
    assert.equal(ledger.applyBinding("binding-new").state, "applied");
    assert.equal(ledger.activeBinding, "binding-new");
    const old = ledger.state("prompt-1");
    assert.equal(old?.state, "in-flight");
    if (old?.state !== "in-flight") return;
    assert.equal(old.binding, "binding-old");
    const next = ledger.submit({ mode: "build" });
    if (next.state !== "in-flight") return assert.fail("new round expected");
    assert.equal(next.binding, "binding-new");
    assert.equal(ledger.draft("prompt-1"), "改动前草稿");
});

test("F12.4b a stale mode binding shows old and active bindings without painting the round as passed", () => {
    const ledger = new RoundLedger({ binding: "binding-old" });
    ledger.submit({ mode: "build" });
    ledger.applyBinding("binding-new");
    const stale = ledger.markBindingStale("prompt-1");
    assert.deepEqual(stale, { state: "mode-binding-stale", promptId: "prompt-1", oldBinding: "binding-old", activeBinding: "binding-new" });
    assert.notEqual(ledger.state("prompt-1")?.state, "settled");
});

test("F12.4b a rejected tool keeps its pairing and never leaves the round permanently busy", () => {
    const ledger = new RoundLedger({ binding: "binding" });
    ledger.submit({ mode: "ask" });
    const rejected = ledger.rejectTool("prompt-1", "call-1", "shell");
    assert.deepEqual(rejected, { state: "tool-rejected", promptId: "prompt-1", callId: "call-1" });
    const pairs = ledger.pairs("prompt-1");
    assert.equal(pairs.length, 1);
    assert.equal(pairs[0].result, "rejected");
    assert.match(pairs[0].detail, /不重放/);
    assert.deepEqual(ledger.canSubmitNew(), { state: "allowed" });
    assert.deepEqual(ledger.settle("prompt-1", "failed"), { state: "settled", promptId: "prompt-1", outcome: "failed" });
    assert.equal(ledger.pairs("prompt-1").length, 1);
});

test("F12.4b an unknown dispatch keeps review and cancel until settled, even after navigation", () => {
    const ledger = new RoundLedger({ binding: "binding" });
    ledger.submit({ mode: "build" });
    const unknown = ledger.markUnknown("prompt-1", "call-9");
    assert.equal(unknown?.state, "unknown-dispatch");
    if (unknown?.state !== "unknown-dispatch") return;
    assert.deepEqual(unknown.actions, ["review", "cancel"]);
    assert.deepEqual(ledger.navigate("layout:other"), { view: "layout:other", unchanged: true });
    assert.equal(ledger.state("prompt-1")?.state, "unknown-dispatch");
    assert.deepEqual(ledger.canSubmitNew(), {
        state: "blocked", reason: "仍有已派发 unknown 的工具调用；先核对或取消再提交新轮次。",
    });
    ledger.settle("prompt-1", "failed");
    assert.deepEqual(ledger.canSubmitNew(), { state: "allowed" });
});

test("F12.4b a later binding change does not rewrite the stale record's original binding", () => {
    const ledger = new RoundLedger({ binding: "binding-1" });
    ledger.submit({ mode: "plan" });
    ledger.applyBinding("binding-2");
    ledger.markBindingStale("prompt-1");
    ledger.applyBinding("binding-3");
    const stale = ledger.state("prompt-1");
    assert.equal(stale?.state, "mode-binding-stale");
    if (stale?.state !== "mode-binding-stale") return;
    assert.equal(stale.oldBinding, "binding-1");
    assert.equal(stale.activeBinding, "binding-2");
});

test("F12.4b unknown lookups and empty ledgers stay safe", () => {
    const ledger = new RoundLedger({ binding: "binding" });
    assert.equal(ledger.state("prompt-404"), null);
    assert.deepEqual(ledger.pairs("prompt-404"), []);
    assert.equal(ledger.draft("prompt-404"), null);
    assert.equal(ledger.markBindingStale("prompt-404"), null);
    assert.equal(ledger.rejectTool("prompt-404", "call", "tool"), null);
    assert.deepEqual(ledger.canSubmitNew(), { state: "allowed" });
});
