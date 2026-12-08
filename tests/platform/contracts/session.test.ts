import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import * as contract from "../../../packages/contracts/src/index.ts";

interface Scenario {
    id: string;
    snapshot: unknown;
    steps: Array<{
        event: unknown;
        result?: string;
        error?: string;
        revision?: number;
        phase: string;
        attemptId: string;
        sequence: number;
        received: number;
    }>;
}

const cases: Scenario[] = JSON.parse(readFileSync(new URL("./scenarios/session.json", import.meta.url), "utf8"));
for (const scenario of cases) {
    test(scenario.id, () => {
        assert.equal(typeof contract.SessionReceiver, "function");
        const receiver = new contract.SessionReceiver(contract.validateContract("SessionSnapshot", scenario.snapshot));
        for (const step of scenario.steps) {
            const receive = () => receiver.receive(JSON.stringify(step.event));
            if (step.error) assert.throws(receive, { code: step.error });
            else assert.equal(receive(), step.result);
            if (step.revision !== undefined) assert.equal(receiver.snapshot.revision, step.revision);
            assert.equal(receiver.snapshot.phase, step.phase);
            assert.equal(receiver.snapshot.attemptId, step.attemptId);
            assert.equal(receiver.snapshot.cursor.sequence, step.sequence);
            assert.equal(receiver.receivedCursor.sequence, step.received);
        }
    });
}

test("accepted and settled only update the tracked operation", () => {
    const { snapshot, steps } = cases.find(scenario => scenario.id === "duplicate-event-id-does-not-apply-twice")!;
    const receiver = new contract.SessionReceiver(contract.validateContract("SessionSnapshot", snapshot));
    const event = contract.validateContract("SessionEvent", steps[0].event);
    assert.equal(event.kind, "settled");
    assert.equal(receiver.receive(JSON.stringify({
        ...event, kind: "accepted", payload: { receipt: { operationId: event.operationId, state: "accepted" } },
    })), "applied");
    assert.equal(receiver.snapshot.phase, "running");
    assert.equal(receiver.snapshot.terminalReceipts.items.length, 0);
    assert.equal(receiver.receive(JSON.stringify({ ...event, eventId: "00000000-0000-0000-0000-000000000088", sequence: 8 })), "applied");
    assert.equal(receiver.snapshot.phase, "running");
    assert.equal(receiver.snapshot.currentOperations.items.length, 0);
    assert.equal(receiver.snapshot.terminalReceipts.items[0].state, "succeeded");
    receiver.disconnect();
    assert.equal(receiver.connectionState, "disconnected");
    assert.equal(receiver.stale, true);
    assert.equal(receiver.snapshot.phase, "running");
});

test("the pure reducer advances across an ignored old attempt", () => {
    const scenario = cases.find(s => s.id === "old-attempt-cannot-block-current-stream")!;
    let snapshot = contract.validateContract("SessionSnapshot", scenario.snapshot);
    for (const step of scenario.steps) {
        snapshot = contract.reduceSession(snapshot, contract.validateContract("SessionEvent", step.event));
        assert.equal(snapshot.cursor.sequence, step.received);
        assert.equal(snapshot.phase, step.phase);
        assert.equal(snapshot.attemptId, step.attemptId);
    }
});

test("install at the same epoch keeps retired attempts rejected", () => {
    const scenario = cases.find(s => s.id === "old-attempt-cannot-block-current-stream")!;
    const initial = contract.validateContract("SessionSnapshot", scenario.snapshot);
    const receiver = new contract.SessionReceiver(initial);
    const first = contract.validateContract("SessionEvent", scenario.steps[0].event);
    assert.equal(first.kind, "state");
    receiver.receive(JSON.stringify(first));
    receiver.install(receiver.snapshot);
    assert.throws(() => receiver.install({ ...receiver.snapshot, attemptId: initial.attemptId }), { code: "CursorExpired" });
    const retired = { ...first, eventId: "00000000-0000-0000-0000-000000000088", attemptId: initial.attemptId,
        sequence: 8, payload: { revision: 5, phase: "idle" } };
    assert.equal(receiver.receive(JSON.stringify(retired)), "ignored");
    assert.equal(receiver.snapshot.phase, "running");
    assert.equal(receiver.snapshot.attemptId, first.attemptId);
});

test("receiver validates raw integer identity before projecting authority", () => {
    const scenario = cases.find(s => s.id === "old-attempt-cannot-block-current-stream")!;
    const receiver = new contract.SessionReceiver(contract.validateContract("SessionSnapshot", scenario.snapshot));
    const frame = JSON.stringify(scenario.steps[0].event).replace('"revision":4', '"revision":4.0000000000000001');
    assert.throws(() => receiver.receive(frame), { code: "InvalidContract" });
    assert.equal(receiver.snapshot.revision, 3);
});

test("a newer snapshot can recover at the retired-attempt limit", () => {
    const scenario = cases.find(s => s.id === "old-attempt-cannot-block-current-stream")!;
    const initial = contract.validateContract("SessionSnapshot", scenario.snapshot);
    const receiver = new contract.SessionReceiver(initial, 1);
    const first = contract.validateContract("SessionEvent", scenario.steps[0].event);
    receiver.receive(JSON.stringify(first));
    const snapshot = {
        ...receiver.snapshot, revision: 5,
        attemptId: "00000000-0000-0000-0000-000000000099",
        cursor: { ...receiver.snapshot.cursor, sequence: 8 },
    };
    receiver.install(snapshot);
    assert.equal(receiver.snapshot.attemptId, snapshot.attemptId);
    const retired = { ...first, sequence: 9, attemptId: initial.attemptId, payload: { revision: 6, phase: "idle" } };
    assert.throws(() => receiver.receive(JSON.stringify(retired)), { code: "CursorExpired" });
    assert.equal(receiver.snapshot.phase, "running");
    receiver.install(snapshot);
    const current = { ...retired, attemptId: snapshot.attemptId };
    assert.equal(receiver.receive(JSON.stringify(current)), "applied");
    assert.equal(receiver.snapshot.phase, "idle");
});
