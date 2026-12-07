import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import * as contracts from "../../../packages/contracts/src/index.ts";
import type { CommandAvailability, CommandAvailabilityRequest } from "../../../packages/contracts/src/index.ts";
import { ActionState } from "../../../apps/desktop/src/workbench/action-state.ts";

const fixtures: Array<{ id: string; input: any }> = JSON.parse(
    readFileSync(new URL("../contracts/fixtures/commands.json", import.meta.url), "utf8"));

function fixture(id: string): any {
    const entry = fixtures.find(candidate => candidate.id === id);
    assert.ok(entry, `fixture ${id}`);
    return structuredClone(entry!.input);
}

function baseRequest(action: string | null = null) {
    const { query: _ignored, ...request } = fixture("draft-request");
    return action === null ? request : { ...request, action };
}

function reply(base: any, issued: CommandAvailabilityRequest, state: Partial<CommandAvailability> = {}): CommandAvailability {
    return { ...base, query: issued.query, contextRevision: issued.query.selectionRevision, ...contracts.commandQueryDigests(issued), ...state };
}

function withContextRevision(request: any, revision: number) {
    return { ...request, context: { ...request.context, contextRevision: revision } };
}

const identity = {
    clientInstanceId: "11111111-1111-4111-8111-111111111111",
    viewId: "22222222-2222-4222-8222-222222222222",
};

test("F12.2 availability binds view identity, revisions and digests into the accept", () => {
    const state = new ActionState(identity);
    const base = baseRequest();
    const issued = state.issue(base);
    assert.equal(state.phase, "pending");
    assert.equal(issued.query.clientInstanceId, identity.clientInstanceId);
    assert.equal(issued.query.viewId, identity.viewId);
    assert.equal(issued.query.selectionRevision, base.context.contextRevision);
    assert.equal(issued.query.inputRevision, 0);
    const needsInput = reply(fixture("needs-input-reply"), issued);
    assert.equal(state.accept(needsInput), true);
    assert.equal(state.phase, "needs-input");
    assert.ok((state.availability?.issues.length ?? 0) > 0);

    const stale = new ActionState(identity);
    const issuedStale = stale.issue(baseRequest());
    const forged = reply(fixture("needs-input-reply"), issuedStale, { query: { ...issuedStale.query, queryId: crypto.randomUUID() } });
    assert.equal(stale.accept(forged), false);
    assert.equal(stale.phase, "pending");
});

test("F12.2 an input change voids the outstanding response even when the selection is unchanged", () => {
    const state = new ActionState(identity);
    const first = state.issue(baseRequest());
    const late = reply(fixture("available-reply"), first);
    state.inputChanged();
    assert.equal(state.accept(late), false);
    assert.equal(state.phase, "idle");
    assert.equal(state.availability, null);
    const second = state.issue(baseRequest());
    assert.equal(second.query.inputRevision, 1);
    assert.equal(state.phase, "pending");
    assert.equal(state.accept(reply(fixture("available-reply"), second)), true);
    assert.equal(state.phase, "available");
});

test("F12.2 a selection change voids the outstanding response", () => {
    const state = new ActionState(identity);
    const first = baseRequest();
    const issued = state.issue(first);
    state.selectionChanged();
    assert.equal(state.accept(reply(fixture("available-reply"), issued)), false);
    const next = state.issue(withContextRevision(baseRequest(), first.context.contextRevision + 1));
    assert.equal(next.query.selectionRevision, first.context.contextRevision + 1);
    assert.equal(state.accept(reply(fixture("available-reply"), next)), true);
});

test("F12.2 query and apply buttons issue independent actions on the same view", () => {
    const queryButton = new ActionState(identity);
    const applyButton = new ActionState(identity);
    const query = queryButton.issue(baseRequest(null));
    const apply = applyButton.issue(baseRequest("apply"));
    assert.equal(query.query.queryId === apply.query.queryId, false);
    const queryReply = reply(fixture("available-reply"), query);
    const applyReply = reply(fixture("available-reply"), apply, { action: "apply" });
    assert.equal(queryButton.accept(applyReply), false);
    assert.equal(applyButton.accept(queryReply), false);
    assert.equal(queryButton.accept(queryReply), true);
    assert.equal(applyButton.accept(applyReply), true);
});

test("F12.2 a disposed view cannot apply late responses and a same-named view starts empty", () => {
    const old = new ActionState(identity);
    const issued = old.issue(baseRequest());
    const late = reply(fixture("needs-input-reply"), issued);
    old.dispose();
    assert.equal(old.accept(late), false);
    assert.equal(old.availability, null);
    assert.throws(() => old.issue(baseRequest()), /disposed/);

    const replacement = new ActionState(identity);
    assert.equal(replacement.accept(late), false);
    const fresh = replacement.issue(baseRequest());
    assert.notEqual(fresh.query.queryId, issued.query.queryId);
});

test("F12.2 unavailable exposes the service reason while the view keeps no local approval state", () => {
    const state = new ActionState(identity);
    const issued = state.issue(baseRequest());
    const unavailable = reply(fixture("unavailable-reply"), issued);
    assert.equal(state.accept(unavailable), true);
    assert.equal(state.phase, "unavailable");
    assert.ok(state.availability?.reasonCode || state.availability?.explanation);
    assert.deepEqual(Object.keys(state).sort(), ["clientInstanceId", "viewId"]);
});
