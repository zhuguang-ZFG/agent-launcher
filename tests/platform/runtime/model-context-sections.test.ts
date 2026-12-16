import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test, type TestContext } from "node:test";
import { digestValue, toolSchemaDigest } from "../../../packages/agent-runtime/src/context/manifest.ts";
import { ContextService } from "../../../packages/agent-runtime/src/context/prepare.ts";
import { freezeModelContext } from "../../../packages/agent-runtime/src/model-context.ts";
import { ContentStore } from "../../../packages/workspace-service/src/content/store.ts";

function setup(t: TestContext) {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), "Embit-context-"));
    const store = ContentStore.create(join(directory, "content"));
    t.after(() => {
        store.close();
        rmSync(directory, { recursive: true, force: true });
    });
    const authorized: string[] = [];
    function freeze(context: unknown, supportsMidConvoSystemMessages = false) {
        const { snapshot } = freezeModelContext({
            service: new ContextService(store), store, snapshotDirectory: join(directory, "snapshots"),
            snapshotId: randomUUID(), sessionId: randomUUID(), sessionRevision: 1, piCheckpointRef: randomUUID(),
            model: { contextWindow: 32768, compat: { supportsMidConvoSystemMessages } }, context,
            reservedOutput: 512, safetyMargin: 64,
            authorize: digest => { authorized.push(digest); return randomUUID(); },
        });
        assert.equal(authorized.at(-1), snapshot.messageManifestDigest);
        return { snapshot, sources: snapshot.sourceRefs.map(ref => Buffer.from(store.get(ref)).toString()) };
    }
    return { freeze, authorized };
}

const user = { role: "user", content: "question" };
const tool = (name: string, description = name) => ({ name, description, parameters: { type: "object", properties: {} } });

test("F09 freezes only replayable Pi turns after failed or aborted assistant output", t => {
    const { freeze } = setup(t);
    const answer = { role: "assistant", stopReason: "stop", content: "prior answer" };
    const next = { role: "user", content: "next question" };
    const expected = freeze({ messages: [user, answer, next] });
    for (const stopReason of ["error", "aborted"]) {
        const partial = { role: "assistant", stopReason, content: [
            { type: "text", text: "unfinished draft" }, { type: "toolCall", id: "unconfirmed" },
        ] };
        const frozen = freeze({ messages: [user, answer, partial, next] });
        assert.deepEqual(frozen.sources, ["question", "prior answer", "next question"]);
        assert.equal(frozen.snapshot.messageManifestDigest, expected.snapshot.messageManifestDigest);
    }
});

test("F09 still rejects unpaired tool calls and stray results before authorization", t => {
    const { freeze, authorized } = setup(t);
    const assistant = { role: "assistant", stopReason: "toolUse", content: [{ type: "toolCall", id: "call" }] };
    const result = { role: "toolResult", toolCallId: "call", content: "unexpected result" };
    assert.throws(() => freeze({ messages: [user, assistant] }), { code: "InvalidInput" });
    assert.throws(() => freeze({ messages: [user, { ...assistant, stopReason: "error" }, result] }),
        { code: "InvalidInput" });
    assert.deepEqual(authorized, []);
});

test("F09 rejects late results across Pi turn boundaries before authorization", t => {
    const { freeze, authorized } = setup(t);
    const assistant = { role: "assistant", stopReason: "toolUse", content: [{ type: "toolCall", id: "A" }] };
    const late = { role: "toolResult", toolCallId: "A", content: "late result" };
    for (const boundary of [
        { ...assistant, stopReason: "error" }, { ...assistant, stopReason: "aborted" },
        { role: "assistant", content: [] }, { role: "user", content: "next" },
    ]) {
        assert.throws(() => freeze({ messages: [user, assistant, boundary, late] }), { code: "InvalidInput" });
    }
    assert.deepEqual(authorized, []);
});

test("AP02.08 seals ordered Pi sections including section-only instructions, replacements and removals", t => {
    const { freeze } = setup(t);
    const messages = [
        { role: "system", content: "", sections: { mode: "build", old: "drop", cwd: "<cwd>工程</cwd>" } },
        user,
        { role: "system", content: [{ type: "text", text: "late" }], sections: { mode: "read", old: null, extra: "" } },
    ];
    const { sources, snapshot } = freeze({ messages });
    assert.deepEqual(sources, ["late\n\nread\n\n<cwd>工程</cwd>", "question"]);
    assert.notEqual(snapshot.messageManifestDigest, freeze({ messages: messages.slice(0, 2) }).snapshot.messageManifestDigest);
    assert.deepEqual(freeze({ systemPrompt: "base", messages }).sources,
        ["base\n\nlate\n\nread\n\n<cwd>工程</cwd>", "question"]);
});

test("AP02.08 preserves in-place Pi section updates when supported", t => {
    const { freeze } = setup(t);
    const { sources } = freeze({ messages: [
        { role: "system", content: "base", sections: { mode: "build" } }, user,
        { role: "system", content: "", sections: { mode: null, cwd: "here" } },
    ] }, true);
    assert.deepEqual(sources, ["base\n\nbuild", "question",
        'Removed system prompt section "mode".\n\nUpdated system prompt section "cwd":\n\nhere']);
});

test("AP02.08 hashes the effective Pi tool declarations after ordered removals and additions", t => {
    const { freeze } = setup(t);
    const current = tool("read", "new");
    const { snapshot } = freeze({ tools: [tool("drop"), tool("read", "old")], messages: [
        { role: "system", content: "", toolsAdded: [tool("inspect")] }, user,
        { role: "system", content: "", toolsRemoved: [{ name: "drop" }, { name: "read" }],
            toolsAdded: [{ ...current, label: "display", execute() {} }] },
    ] });
    const schemas = [current, tool("inspect")].map(value => ({ name: value.name, digest: digestValue(value) }));
    assert.equal(snapshot.toolSchemaDigest, toolSchemaDigest(true, schemas));
    const changed = freeze({ tools: [tool("read"), tool("inspect")], messages: [user] });
    assert.equal(snapshot.messageManifestDigest, changed.snapshot.messageManifestDigest);
    assert.notEqual(snapshot.promptSnapshotDigest, changed.snapshot.promptSnapshotDigest);
});

test("AP02.08 rejects malformed system sections and tool deltas before authorization", t => {
    const { freeze, authorized } = setup(t);
    for (const change of [{ sections: [] }, { sections: { cwd: 1 } }, { toolsRemoved: ["read"] },
        { toolsAdded: {} }, { toolsAdded: [{ name: "read" }] }, { toolsRemoved: [{ name: "" }] }]) {
        assert.throws(() => freeze({ messages: [{ role: "system", content: "", ...change }, user] }), { code: "InvalidInput" });
    }
    assert.deepEqual(authorized, []);
});
