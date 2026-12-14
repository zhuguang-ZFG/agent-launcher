import assert from "node:assert/strict";
import { test } from "node:test";
import { freezeRelayPolicy, createRelayController } from "../../../packages/agent-runtime/src/relay-policy.ts";

const base = { id: "chipdeck.relay.bounded", version: "1.0.0-design", frozenAt: 1_000 };

function policy(limits: { tokens: number; calls: number; durationMs: number }) {
    return freezeRelayPolicy({ ...base, limits });
}

test("AP16.05 frozen relay policy refuses widening attempts", () => {
    const frozen = policy({ tokens: 100, calls: 3, durationMs: 60_000 });
    assert.ok(Object.isFrozen(frozen) && Object.isFrozen(frozen.limits));
    // Deliberate mutable view: proves the frozen limits reject widening even through a cast.
    const mutable = frozen.limits as { tokens: number };
    assert.throws(() => {
        mutable.tokens = 10_000;
    });
    assert.equal(frozen.limits.tokens, 100);
    assert.equal(freezeRelayPolicy({ ...base, limits: { tokens: 100, calls: 3, durationMs: 60_000 } }).digest, frozen.digest);
    assert.notEqual(freezeRelayPolicy({ ...base, limits: { tokens: 101, calls: 3, durationMs: 60_000 } }).digest, frozen.digest);
});

test("AP16.05 parent tokens accumulate across attempts and exhaustion stops the relay", () => {
    const relay = createRelayController(policy({ tokens: 100, calls: 5, durationMs: 60_000 }));
    relay.admit("op-1", 1_100);
    relay.settle("op-1", "failed", 40);
    assert.deepEqual(relay.recover(1_200), { action: "relay", reason: "attempt-failed" });
    relay.admit("op-2", 1_300);
    relay.settle("op-2", "failed", 60);
    assert.equal(relay.snapshot().spentTokens, 100);
    assert.deepEqual(relay.recover(1_400), { action: "stop", reason: "tokens-exhausted" });
    assert.throws(() => relay.admit("op-3", 1_500), /relay token limit reached/);
    assert.equal(relay.snapshot().attempts.length, 2);
});

test("AP16.05 call limit and deadline both stop recovery inside the frozen policy", () => {
    const calls = createRelayController(policy({ tokens: 1_000, calls: 2, durationMs: 60_000 }));
    calls.admit("op-1", 1_100);
    calls.settle("op-1", "failed", 1);
    calls.admit("op-2", 1_200);
    calls.settle("op-2", "failed", 1);
    assert.deepEqual(calls.recover(1_300), { action: "stop", reason: "calls-exhausted" });
    assert.throws(() => calls.admit("op-3", 1_400), /relay call limit reached/);

    const deadline = createRelayController(policy({ tokens: 1_000, calls: 5, durationMs: 5_000 }));
    deadline.admit("op-1", 1_100);
    deadline.settle("op-1", "failed", 1);
    assert.deepEqual(deadline.recover(6_000), { action: "stop", reason: "deadline-exhausted" });
    assert.throws(() => deadline.admit("op-2", 6_001), /relay deadline reached/);
});

test("AP16.05 unknown keeps its receipt and never auto-continues or replays", () => {
    const relay = createRelayController(policy({ tokens: 100, calls: 5, durationMs: 60_000 }));
    relay.admit("op-1", 1_100);
    relay.settle("op-1", "unknown");
    const before = relay.snapshot();
    assert.deepEqual(relay.recover(1_200), { action: "stop", reason: "unknown-receipt-retained" });
    assert.deepEqual(relay.snapshot(), before);
    assert.throws(() => relay.admit("op-2", 1_300), /unknown relay attempt must be resolved/);
    relay.resolveUnknown("op-1", 30);
    assert.equal(relay.snapshot().spentTokens, 30);
    assert.deepEqual(relay.recover(1_400), { action: "stop", reason: "unknown-receipt-retained" });
    assert.equal(relay.snapshot().attempts.length, 1);
    assert.throws(() => relay.resolveUnknown("op-1", 1), /already resolved/);
});

test("AP16.05 cancelled attempts retain the receipt while explicit admission stays bounded", () => {
    const relay = createRelayController(policy({ tokens: 100, calls: 2, durationMs: 60_000 }));
    relay.admit("op-1", 1_100);
    relay.settle("op-1", "cancelled", 10);
    assert.deepEqual(relay.recover(1_200), { action: "stop", reason: "cancelled-receipt-retained" });
    assert.equal(relay.snapshot().attempts.length, 1);
    relay.admit("op-2", 1_300);
    relay.settle("op-2", "completed", 20);
    assert.deepEqual(relay.recover(1_400), { action: "complete" });
    assert.equal(relay.snapshot().policyDigest, policy({ tokens: 100, calls: 2, durationMs: 60_000 }).digest);
});

test("AP16.05 settlement is terminal and in-flight attempts block recovery", () => {
    const relay = createRelayController(policy({ tokens: 100, calls: 3, durationMs: 60_000 }));
    relay.admit("op-1", 1_100);
    assert.deepEqual(relay.recover(1_150), { action: "stop", reason: "awaiting-settlement" });
    assert.throws(() => relay.admit("op-2", 1_160), /no terminal outcome/);
    relay.settle("op-1", "failed", 5);
    assert.throws(() => relay.settle("op-1", "completed", 5), /already settled/);
    assert.throws(() => relay.settle("op-9", "failed"), /not admitted/);
});
