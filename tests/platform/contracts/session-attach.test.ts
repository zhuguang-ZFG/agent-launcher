import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import * as contract from "../../../packages/contracts/src/index.ts";

interface Scenario {
    snapshot: { sessionId: string };
}

const scenarios: Scenario[] = JSON.parse(
    readFileSync(new URL("./scenarios/session.json", import.meta.url), "utf8"),
);
const snapshot = scenarios[0].snapshot;

test("SessionAttachRequest carries only the target session and optional creation attributes", () => {
    const projectId = "00000000-0000-0000-0000-000000000010";
    const request = { sessionId: snapshot.sessionId, create: true, projectId };
    assert.deepEqual(contract.validateContract("SessionAttachRequest", request), request);
    assert.throws(
        () => contract.validateContract("SessionAttachRequest", { sessionId: "not-a-uuid" }),
        { code: "InvalidContract" },
    );
    assert.throws(
        () => contract.validateContract("SessionAttachRequest", {
            sessionId: snapshot.sessionId,
            ownerSid: "S-1-5-21-1",
        }),
        { code: "InvalidContract" },
    );
});

test("SessionAttachResult reports creation once and returns the authoritative snapshot", () => {
    const result = { sessionId: snapshot.sessionId, created: false, snapshot };
    assert.equal(contract.validateContract("SessionAttachResult", result).snapshot, snapshot);
    assert.throws(
        () => contract.validateContract("SessionAttachResult", {
            sessionId: snapshot.sessionId,
            created: "no",
            snapshot,
        }),
        { code: "InvalidContract" },
    );
});
