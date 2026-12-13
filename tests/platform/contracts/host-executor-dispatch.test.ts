import assert from "node:assert/strict";
import { test } from "node:test";
import { validateContract } from "../../../packages/contracts/src/index.ts";
import type { ExecutorDispatchRequest, ExecutorDispatchResult } from "../../../packages/contracts/src/system-integration.ts";

const ref = {
    id: "11111111-1111-4111-8111-111111111111",
    version: "1",
    digest: "a".repeat(64),
};

const binding = {
    executorProfileRef: ref,
    parentOperationId: "11111111-1111-4111-8111-111111111111",
    remoteRunId: "run-1",
    executorBootId: "boot-1",
    processClaimId: "claim-1",
    authorityBinding: {
        rootId: "root-1",
        restoreGeneration: "gen-1",
        authorityId: "authority-1",
        authorityEpoch: "epoch-1",
        fencingToken: "token-1",
    },
    inputManifestRef: ref,
};

const validRequest: ExecutorDispatchRequest = {
    binding,
    executable: "/usr/bin/cmake",
    args: ["--build", "."],
    timeoutMs: 60000,
};

const validResult: ExecutorDispatchResult = {
    status: "succeeded",
    exitCode: 0,
    timedOut: false,
};

test("executor.dispatch contracts accept valid request/result samples", () => {
    assert.deepEqual(validateContract("ExecutorDispatchRequest", validRequest), validRequest);
    assert.deepEqual(validateContract("ExecutorDispatchResult", validResult), validResult);
    // timeoutMs is optional
    validateContract("ExecutorDispatchRequest", { binding, executable: "make", args: [] });
    // running result: exitCode null is schema-valid (semantics server-side)
    validateContract("ExecutorDispatchResult", { status: "running", exitCode: null, timedOut: false });
});

test("executor.dispatch request mutations are rejected", () => {
    assert.throws(() => validateContract("ExecutorDispatchRequest", { ...validRequest, extra: true }), { code: "InvalidContract" });
    const { binding: _b, ...noBinding } = validRequest;
    assert.throws(() => validateContract("ExecutorDispatchRequest", noBinding), { code: "InvalidContract" });
    const { executable: _e, ...noExecutable } = validRequest;
    assert.throws(() => validateContract("ExecutorDispatchRequest", noExecutable), { code: "InvalidContract" });
    assert.throws(() => validateContract("ExecutorDispatchRequest", { ...validRequest, args: ["ok", 1] }), { code: "InvalidContract" });
    assert.throws(() => validateContract("ExecutorDispatchRequest", { ...validRequest, timeoutMs: 0 }), { code: "InvalidContract" });
    assert.throws(() => validateContract("ExecutorDispatchRequest", { ...validRequest, executable: "" }), { code: "InvalidContract" });
});

test("executor.dispatch result mutations are rejected", () => {
    const { exitCode: _x, ...noExitCode } = validResult;
    assert.throws(() => validateContract("ExecutorDispatchResult", noExitCode), { code: "InvalidContract" });
    assert.throws(() => validateContract("ExecutorDispatchResult", { ...validResult, status: "oops" }), { code: "InvalidContract" });
    assert.throws(() => validateContract("ExecutorDispatchResult", { ...validResult, extra: true }), { code: "InvalidContract" });
    assert.throws(() => validateContract("ExecutorDispatchResult", { ...validResult, exitCode: "0" }), { code: "InvalidContract" });
});
