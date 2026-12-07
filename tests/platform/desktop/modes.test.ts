import assert from "node:assert/strict";
import { test } from "node:test";
import { ModeSession, type ModeAxes } from "../../../apps/desktop/src/features/agent/mode-state.ts";

const axes: ModeAxes = Object.freeze({
    mode: "ask", policy: "policy:default", environment: "env:demo", model: "model:demo", layout: "layout:default",
});

const session = (overrides: Partial<{ revision: number; serviceAvailable: boolean }> = {}) =>
    new ModeSession({ revision: overrides.revision ?? 1, axes, serviceAvailable: overrides.serviceAvailable ?? true });

test("F12.4a a mode preview applies to later prompts while the in-flight prompt keeps its mode", () => {
    const modes = session();
    const submitted = modes.submitPrompt("prompt-1");
    assert.deepEqual(submitted, { state: "submitted", promptId: "prompt-1", mode: "ask" });

    const preview = modes.previewChange("build", 1);
    assert.equal(preview.state, "preview");
    if (preview.state !== "preview") return;
    assert.equal(preview.from, "ask");
    assert.equal(preview.to, "build");
    assert.equal(preview.appliesTo, "subsequent");
    assert.deepEqual(preview.inFlight, { promptId: "prompt-1", mode: "ask" });

    const applied = modes.apply(preview.previewId);
    assert.equal(applied.state, "applied");
    assert.equal(modes.inFlight?.mode, "ask");
    assert.deepEqual(modes.submitPrompt("prompt-2"), { state: "submitted", promptId: "prompt-2", mode: "build" });
});

test("F12.4a a revision conflict refuses the preview and leaves the state untouched", () => {
    const modes = session({ revision: 5 });
    const conflict = modes.previewChange("plan", 4);
    assert.deepEqual(conflict, { state: "conflict", expectedRevision: 4, actualRevision: 5 });
    assert.equal(modes.axes.mode, "ask");
    assert.equal(modes.revision, 5);
});

test("F12.4a a missing mode service reports unavailability instead of a fake switch", () => {
    const modes = session({ serviceAvailable: false });
    const preview = modes.previewChange("build", 1);
    assert.equal(preview.state, "unavailable");
    if (preview.state !== "unavailable") return;
    assert.equal(preview.target, "build");
    assert.match(preview.reason, /session\.mode/);

    const applied = modes.apply("mode-preview-1");
    assert.equal(applied.state, "unavailable");
    assert.equal(modes.axes.mode, "ask");
    assert.equal(modes.revision, 1);
});

test("F12.4a applying a preview changes only the mode axis", () => {
    const modes = session();
    const preview = modes.previewChange("plan", 1);
    if (preview.state !== "preview") return assert.fail("preview expected");
    const applied = modes.apply(preview.previewId);
    assert.equal(applied.state, "applied");
    assert.deepEqual(applied.axes, {
        mode: "plan", policy: "policy:default", environment: "env:demo", model: "model:demo", layout: "layout:default",
    });
    assert.equal(modes.revision, 2);
});

test("F12.4a a stale preview cannot overwrite a newer mode revision", () => {
    const modes = session();
    const first = modes.previewChange("build", 1);
    const second = modes.previewChange("plan", 1);
    if (first.state !== "preview" || second.state !== "preview") return assert.fail("previews expected");
    assert.equal(modes.apply(first.previewId).state, "applied");
    assert.deepEqual(modes.apply(second.previewId), { state: "stale", previewId: second.previewId });
    assert.equal(modes.axes.mode, "build");
    assert.equal(modes.revision, 2);
});

test("F12.4a unknown previews and settled in-flight prompts are refused cleanly", () => {
    const modes = session();
    assert.deepEqual(modes.apply("mode-preview-404"), { state: "unknown-preview", previewId: "mode-preview-404" });
    assert.deepEqual(modes.previewChange("ask", 1), { state: "unchanged", mode: "ask" });
    assert.equal(modes.finishPrompt("prompt-404"), false);
    modes.submitPrompt("prompt-1");
    assert.equal(modes.finishPrompt("prompt-1"), true);
    assert.equal(modes.inFlight, null);
    assert.equal(modes.finishPrompt("prompt-1"), false);
});
