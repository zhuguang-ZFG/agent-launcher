import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import * as contracts from "../../../packages/contracts/src/index.ts";
import type { PromptAdmissionState, PromptAdmissionRequest, FrozenPromptRequest } from "../../../packages/contracts/src/index.ts";

const fixtures: {
    id: string; state: PromptAdmissionState; request: PromptAdmissionRequest; previous?: FrozenPromptRequest;
    result?: "new" | "existing"; error?: string;
}[] = JSON.parse(readFileSync(new URL("./scenarios/input-admission.json", import.meta.url), "utf8"));
for (const fixture of fixtures) {
    test(fixture.id, () => {
        const check = () => contracts.checkP1Prompt(fixture.state, fixture.request, fixture.previous);
        if (fixture.error) assert.throws(check, { code: fixture.error });
        else assert.equal(check(), fixture.result);
    });
}

test("late acceptance clears only the matching draft in the same session", () => {
    const fixture = fixtures[0];
    const association = {
        sessionId: "00000000-0000-0000-0000-000000000003",
        draftId: "00000000-0000-0000-0000-000000000004",
        draftRevision: 3, submittedContentDigest: fixture.request.requestDigest, operationId: fixture.request.operationId,
    };
    assert.equal(contracts.matchesSubmission(association, association), true);
    assert.equal(contracts.matchesSubmission({ ...association, draftRevision: 4 }, association), false);
    assert.equal(contracts.matchesSubmission({ ...association, submittedContentDigest: "f".repeat(64) }, association), false);
    assert.equal(contracts.matchesSubmission({ ...association, sessionId: association.draftId }, association), false);
});

test("two windows fence stale input until the required snapshot watermark", () => {
    const scenarios: { snapshot: unknown; event: unknown; candidates: { snapshot: unknown; error?: string }[] }[] =
        JSON.parse(readFileSync(new URL("./scenarios/input-sync.json", import.meta.url), "utf8"));
    const scenario = scenarios[0];
    const initial = contractSnapshot(scenario.snapshot);
    const event = contracts.validateContract("SessionEvent", scenario.event);
    const earlier = { ...initial, cursor: { ...initial.cursor, sequence: initial.cursor.sequence - 1 } };
    const capped = new contracts.SessionReceiver(earlier, 1);
    const priorEvent = {
        ...event, eventId: "00000000-0000-0000-0000-000000000099", kind: "state", sequence: initial.cursor.sequence,
        payload: { revision: initial.revision, phase: initial.phase },
    };
    assert.equal(capped.receive(contracts.canonicalize(priorEvent)), "ignored");
    const windows = [new contracts.SessionReceiver(initial), capped];
    assert.throws(() => contracts.reduceSession(initial, event), { code: "CursorExpired" });
    for (const window of windows) {
        assert.equal(window.inputAccepting, true);
        assert.throws(() => window.receive(contracts.canonicalize(event)), { code: "CursorExpired" });
        assert.equal(window.receivedCursor.sequence, event.sequence);
        assert.equal(window.inputAccepting, false);
        for (const candidate of scenario.candidates) {
            if (candidate.error) {
                assert.throws(() => window.install(contractSnapshot(candidate.snapshot)), { code: candidate.error });
                assert.equal(window.inputAccepting, false);
            } else {
                window.install(contractSnapshot(candidate.snapshot));
            }
        }
        assert.equal(window.stale, false);
        assert.equal(window.inputAccepting, false);
        assert.equal(window.snapshot.admissionEpoch, initial.admissionEpoch + 1);
    }
});

function contractSnapshot(value: unknown) {
    return contracts.validateContract("SessionSnapshot", value);
}
