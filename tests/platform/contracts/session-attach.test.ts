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

test("SessionStateRequest and SessionState are minimal and read-only", () => {
    assert.deepEqual(
        contract.validateContract("SessionStateRequest", { sessionId: snapshot.sessionId }),
        { sessionId: snapshot.sessionId },
    );
    assert.deepEqual(
        contract.validateContract("SessionState", { sessionId: snapshot.sessionId, revision: 2, phase: "idle" }),
        { sessionId: snapshot.sessionId, revision: 2, phase: "idle" },
    );
    for (const request of [
        { sessionId: snapshot.sessionId, create: true },
        { sessionId: snapshot.sessionId, pageSize: 64 },
    ]) {
        assert.throws(() => contract.validateContract("SessionStateRequest", request), { code: "InvalidContract" });
    }
    assert.throws(
        () => contract.validateContract("SessionState", { sessionId: snapshot.sessionId, revision: -1, phase: "idle" }),
        { code: "InvalidContract" },
    );
});

test("SessionSnapshotRequest is read-only and bounds paging", () => {
    assert.deepEqual(
        contract.validateContract("SessionSnapshotRequest", { sessionId: snapshot.sessionId, pageSize: 64 }),
        { sessionId: snapshot.sessionId, pageSize: 64 },
    );
    for (const pageSize of [0, 65]) {
        assert.throws(
            () => contract.validateContract("SessionSnapshotRequest", { sessionId: snapshot.sessionId, pageSize }),
            { code: "InvalidContract" },
        );
    }
    assert.throws(
        () => contract.validateContract("SessionSnapshotRequest", {
            sessionId: snapshot.sessionId,
            create: true,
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
