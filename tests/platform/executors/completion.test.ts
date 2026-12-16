import assert from "node:assert/strict";
import { createHash, generateKeyPairSync, sign } from "node:crypto";
import { test } from "node:test";
import { canonicalize, type ExecutorRunBinding } from "../../../packages/contracts/src/index.ts";
import { checkCompletion, completionPayload, createCompletionAuthority, verifyHostCompletion,
    type VerifiedCompletionRun } from "../../../packages/workspace-service/src/executors/completion.ts";
import { E19DispatchPool, type DispatchDecision } from "../../../packages/workspace-service/src/executors/pool.ts";

const { publicKey, privateKey } = generateKeyPairSync("ed25519");
const decision: DispatchDecision = {
    tenantId: "alice", taskId: "simulate", capability: "ngspice", executorId: "node-1", runId: "run-1",
    inputSha256: "a".repeat(64), state: "dispatched", userConfirmationRequired: false,
};
const binding: ExecutorRunBinding = {
    remoteRunId: decision.runId, parentOperationId: "op-1", processClaimId: "claim-1", executorBootId: "boot-1",
    authorityBinding: { rootId: "root-1", restoreGeneration: "1", authorityId: "host-1", authorityEpoch: "1", fencingToken: "1" },
    executorProfileRef: { id: "11111111-1111-4111-8111-111111111111", version: "1", digest: "b".repeat(64) },
    inputManifestRef: { id: "22222222-2222-4222-8222-222222222222", version: "1", digest: decision.inputSha256 },
};
const spec = { executable: "ngspice", args: ["-b", "分压.cir"] };
const completion = {
    tenantId: decision.tenantId, taskId: decision.taskId, executorId: decision.executorId, remoteRunId: decision.runId,
    inputSha256: decision.inputSha256, projectId: "project-1", toolchainSha256: "c".repeat(64), outputSha256: "d".repeat(64),
};
const now = 1_800_000_000_000;
const validity = { issuedAt: now, expiresAt: now + 1_000 };

const plan = { tenantId: decision.tenantId, taskId: decision.taskId, projectId: completion.projectId,
    toolchainSha256: completion.toolchainSha256 };

function verifiedRun(capability = "ngspice", frozenPlan: VerifiedCompletionRun["plan"] = plan,
    path = "ngspice.log", reservation = decision): VerifiedCompletionRun {
    const frozen = structuredClone({ decision: { ...reservation, capability },
        binding: { ...binding, remoteRunId: reservation.runId }, spec, plan: frozenPlan });
    const bindingSha256 = createHash("sha256").update(canonicalize(frozen)).digest("hex");
    return { ...frozen, bindingSha256, expiresAt: validity.expiresAt,
        artifact: { bindingSha256, path, sha256: completion.outputSha256 },
        termination: { bindingSha256, processTreeTerminated: true, status: "succeeded", exitCode: 0 } };
}

test("E19 custodian issues a pool-compatible v1 proof using only the original run ID", async t => {
    t.mock.method(Date, "now", () => now);
    const run = verifiedRun();
    const authority = createCompletionAuthority({ publicKey, readVerifiedRuns: async id => {
        assert.equal(id, decision.runId);
        return [run];
    }, sign: async bytes => {
        run.spec.args.reverse();
        run.artifact.sha256 = "e".repeat(64);
        return sign(null, bytes, privateKey);
    } });
    assert.deepEqual(Object.keys(authority).sort(), ["proofFor", "publicKey", "signedRunFor"]);
    const proof = await authority.proofFor(decision.runId);
    assert.deepEqual(proof, issue());
    assert.equal(checkCompletion(publicKey, proof, decision, binding, spec, completion), true);
    assert.equal(checkCompletion(publicKey, proof, decision, binding, spec, { ...completion, outputSha256: run.artifact.sha256 }), false);
});

test("E19 Host evidence belongs to one launch, output and terminal status", async t => {
    t.mock.method(Date, "now", () => now);
    const run = verifiedRun();
    const authority = createCompletionAuthority({ publicKey, readVerifiedRuns: async () => [run],
        sign: async bytes => sign(null, bytes, privateKey) });
    const success = { status: "succeeded", exitCode: 0 };
    assert.equal(await verifyHostCompletion(authority, decision.runId, run.bindingSha256, success), true);
    assert.equal(await verifyHostCompletion(authority, decision.runId, "e".repeat(64), success), false);
    for (const status of ["failed", "cancelled"]) {
        assert.equal(await verifyHostCompletion(authority, decision.runId, run.bindingSha256, { ...success, status }), false);
    }
    const signed = (await authority.signedRunFor!(decision.runId))!;
    signed.run.artifact.sha256 = "a".repeat(64);
    assert.equal(await verifyHostCompletion({ ...authority, signedRunFor: async () => signed }, decision.runId, run.bindingSha256, success), false);
});

test("E19 proof for an active pool assignment does not release its capacity", async t => {
    t.mock.method(Date, "now", () => now);
    const authority = createCompletionAuthority({ publicKey, readVerifiedRuns: async id => {
        const current = pool.assignment(decision.tenantId, decision.taskId);
        return current?.runId === id ? [verifiedRun(current.capability, plan, "ngspice.log", current)] : [];
    }, sign: async bytes => sign(null, bytes, privateKey) });
    const pool: E19DispatchPool = new E19DispatchPool([{ id: decision.executorId, available: true, productAdmitted: true,
        activeTasks: 0, maxTasks: 1, capabilities: [decision.capability] }], { productDispatchEnabled: true, completionAuthority: authority });
    for (const id of [decision.taskId, "queued"]) pool.enqueue({ id, capability: decision.capability,
        tenantId: decision.tenantId, inputSha256: decision.inputSha256 });
    const current = pool.dispatchNext()!;
    const proof = await authority.proofFor(current.runId);
    assert.equal(checkCompletion(publicKey, proof, current, { ...binding, remoteRunId: current.runId },
        spec, { ...completion, remoteRunId: current.runId }), true);
    assert.equal(pool.complete(current.tenantId, current.taskId, proof), false);
    assert.equal(pool.dispatchNext(), undefined);
});

test("E19 missing, ambiguous, stale or unverified run evidence never reaches the signer", async t => {
    t.mock.method(Date, "now", () => now);
    const run = verifiedRun();
    let rows: VerifiedCompletionRun[] = [];
    let calls = 0;
    const authority = createCompletionAuthority({ publicKey, readVerifiedRuns: async () => rows,
        sign: async bytes => { calls++; return sign(null, bytes, privateKey); } });
    assert.equal(await authority.proofFor(decision.runId), undefined);
    rows = [run, run];
    assert.equal(await authority.proofFor(decision.runId), undefined);
    rows = [run];
    assert.equal(await authority.proofFor("other"), undefined);
    for (const changes of [
        { termination: undefined }, { artifact: undefined }, { expiresAt: now }, { expiresAt: now + 0.1 },
        { termination: { ...run.termination, processTreeTerminated: false } },
        { termination: { ...run.termination, status: "failed", exitCode: 5 } },
        { termination: { ...run.termination, status: "unknown" } },
        { termination: { ...run.termination, bindingSha256: "b".repeat(64) } },
        { artifact: { ...run.artifact, bindingSha256: "b".repeat(64) } },
        { artifact: { ...run.artifact, sha256: "invalid" } }, { artifact: { ...run.artifact, path: "other.log" } },
        { plan: { ...plan, projectId: "other" } }, { spec: { ...spec, args: [] } },
        { decision: { ...decision, executorId: "other" } }, { binding: { ...binding, processClaimId: "other" } },
        { binding: { ...binding, authorityBinding: undefined } },
        verifiedRun("ngspice", { ...plan, tenantId: "bob" }), verifiedRun("query"),
    ]) {
        rows = [{ ...run, ...changes } as VerifiedCompletionRun];
        assert.equal(await authority.proofFor(decision.runId), undefined);
    }
    assert.equal(calls, 0);
});

test("E19 custodian binds firmware to its verified manifest and ERC findings to exit 5", async t => {
    t.mock.method(Date, "now", () => now);
    const firmware = { ...plan, target: "esp32s3", path: "out/image.bin" };
    const erc = { ...plan, version: "9", projectSha256: "f".repeat(64), source: "root.kicad_sch", path: "root.erc.json" };
    const identity = { executorId: decision.executorId, remoteRunId: decision.runId, inputSha256: decision.inputSha256 };
    let run = verifiedRun("esp32", firmware, "firmware-manifest.json");
    const authority = createCompletionAuthority({ publicKey, readVerifiedRuns: async () => [run],
        sign: async bytes => sign(null, bytes, privateKey) });
    const verify = async (receipt: unknown) => checkCompletion(publicKey, await authority.proofFor(decision.runId),
        run.decision, binding, spec, receipt);
    assert.equal(await authority.proofFor(decision.runId), undefined);
    run.artifact.remoteRoot = "/srv/runs";
    assert.equal(await verify({ ...firmware, ...identity, remoteRoot: "/srv/runs", manifestSha256: run.artifact.sha256 }), true);
    run.artifact.path = firmware.path;
    assert.equal(await authority.proofFor(decision.runId), undefined);
    run = verifiedRun("kicad-erc", erc, erc.path);
    const receipt = { ...erc, ...identity, outputSha256: run.artifact.sha256 };
    assert.equal(await verify({ ...receipt, status: "clean" }), true);
    run.termination.status = "failed";
    run.termination.exitCode = 5;
    assert.equal(await verify({ ...receipt, status: "violations" }), true);
    run.termination.exitCode = 4;
    assert.equal(await authority.proofFor(decision.runId), undefined);
});

test("E19 custodian rejects invalid key configuration, wrong signature and expiry during signing", async t => {
    let clock = now;
    t.mock.method(Date, "now", () => clock);
    const source = { publicKey, readVerifiedRuns: async () => [verifiedRun()],
        sign: async (bytes: Uint8Array) => sign(null, bytes, privateKey) };
    assert.throws(() => createCompletionAuthority({ ...source, publicKey: privateKey }), /invalid completion custodian/u);
    const other = createCompletionAuthority({ ...source, publicKey: generateKeyPairSync("ed25519").publicKey });
    assert.equal(await other.proofFor(decision.runId), undefined);
    const slow = createCompletionAuthority({ ...source, sign: async bytes => {
        clock = validity.expiresAt;
        return source.sign(bytes);
    } });
    assert.equal(await slow.proofFor(decision.runId), undefined);
});

function issue(window = validity) {
    const payload = canonicalize({ domain: "embit.e19.completion.v1", decision, binding, spec, completion, ...window });
    return { ...window, signature: sign(null, Buffer.from(payload), privateKey).toString("base64") };
}

test("E19 accepts canonical v1 completion bytes with an inclusive start and exclusive expiry", t => {
    t.mock.method(Date, "now", () => now);
    const proof = issue();
    const payload = completionPayload(decision, binding, spec, completion, proof);
    assert.equal(sign(null, payload, privateKey).toString("base64"), proof.signature);
    assert.equal(checkCompletion(publicKey, proof, decision, binding, { args: spec.args, executable: spec.executable }, completion), true);
    for (const window of [
        { ...validity, issuedAt: now + 1 },
        { issuedAt: now - 1_000, expiresAt: now },
        { ...validity, issuedAt: now - 0.5 },
        { ...validity, expiresAt: Number.MAX_SAFE_INTEGER + 1 },
    ]) {
        assert.equal(checkCompletion(publicKey, issue(window), decision, binding, spec, completion), false);
    }
});

test("E19 signatures bind reservation, live claim, command, receipt and validity", t => {
    t.mock.method(Date, "now", () => now);
    const proof = issue();
    for (const change of [{ tenantId: "bob" }, { runId: "run-2" }, { executorId: "node-2" }, { inputSha256: "e".repeat(64) }]) {
        assert.equal(checkCompletion(publicKey, proof, { ...decision, ...change }, binding, spec, completion), false);
    }
    const stale = { ...binding, authorityBinding: { ...binding.authorityBinding, fencingToken: "2" } };
    assert.equal(checkCompletion(publicKey, proof, decision, stale, spec, completion), false);
    assert.equal(checkCompletion(publicKey, proof, decision, binding, { ...spec, args: [...spec.args].reverse() }, completion), false);
    assert.equal(checkCompletion(publicKey, proof, decision, binding, spec, { ...completion, outputSha256: "e".repeat(64) }), false);
    assert.equal(checkCompletion(publicKey, { ...proof, expiresAt: now + 2_000 }, decision, binding, spec, completion), false);
});

test("E19 rejects missing proof, wrong keys and noncanonical base64 signatures", t => {
    t.mock.method(Date, "now", () => now);
    const proof = issue();
    assert.equal(checkCompletion(publicKey, undefined, decision, binding, spec, completion), false);
    for (const key of [privateKey, generateKeyPairSync("ed25519").publicKey, generateKeyPairSync("x25519").publicKey]) {
        assert.equal(checkCompletion(key, proof, decision, binding, spec, completion), false);
    }
    // A 64-byte signature has four unused bits in its last base64 digit.
    const alias = proof.signature.slice(0, -3) + String.fromCharCode(proof.signature.charCodeAt(85) + 1) + "==";
    assert.deepEqual(Buffer.from(alias, "base64"), Buffer.from(proof.signature, "base64"));
    for (const signature of [alias, proof.signature.slice(0, -2), Buffer.alloc(64).toString("base64")]) {
        assert.equal(checkCompletion(publicKey, { ...proof, signature }, decision, binding, spec, completion), false);
    }
});
